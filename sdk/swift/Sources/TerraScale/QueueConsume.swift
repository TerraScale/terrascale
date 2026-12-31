import Foundation

public enum QueueDecision: Sendable, Equatable {
    case ack
    case retry(delayMs: Int64 = 0)
}

public struct QueueConsumeOptions: Sendable {
    public let concurrency: Int
    public let waitMs: Int
    public let visibilitySeconds: Int?
    public let autoExtend: Bool
    public let maxMessages: Int64?
    public let fixedRetryDelayMs: Int64?
    public let retryDelayMs: (@Sendable (_ attempt: Int, _ error: Error) -> Int64)?
    public let onError: (@Sendable (TerraScaleError) -> Void)?
    public let onHandlerError: (@Sendable (Error, String) -> Void)?

    public init(
        concurrency: Int = 1,
        waitMs: Int = terraScaleDefaultQueueWaitMs,
        visibilitySeconds: Int? = nil,
        autoExtend: Bool = true,
        maxMessages: Int64? = nil,
        fixedRetryDelayMs: Int64? = nil,
        retryDelayMs: (@Sendable (_ attempt: Int, _ error: Error) -> Int64)? = nil,
        onError: (@Sendable (TerraScaleError) -> Void)? = nil,
        onHandlerError: (@Sendable (Error, String) -> Void)? = nil
    ) {
        self.concurrency = concurrency
        self.waitMs = waitMs
        self.visibilitySeconds = visibilitySeconds
        self.autoExtend = autoExtend
        self.maxMessages = maxMessages
        self.fixedRetryDelayMs = fixedRetryDelayMs
        self.retryDelayMs = retryDelayMs
        self.onError = onError
        self.onHandlerError = onHandlerError
    }
}

public struct QueueConsumeSummary: Sendable, Equatable {
    public let received: Int64
    public let acknowledged: Int64
    public let retried: Int64
    public let failed: Int64
    public let leaseLost: Int64
}

private func isTransientReceiveError(_ error: TerraScaleError) -> Bool {
    if error.isRetryable {
        return true
    }
    if terraScaleNonRetryableCodes.contains(error.code) {
        return false
    }
    switch error.kind {
    case .network, .timeout:
        return true
    case .http:
        return error.status == 429 || error.status == 502 || error.status == 503 || error.status == 504
    case .aborted, .parse, .invalid:
        return false
    }
}

private func releaseMessages<T: Codable & Sendable>(
    queue: QueueHandle<T>,
    messages: [QueueMessage<T>]
) async {
    let refs = messages.map(\.ref)
    let parts = stride(from: 0, to: refs.count, by: terraScaleMaxQueueBatch).map {
        Array(refs[$0..<min($0 + terraScaleMaxQueueBatch, refs.count)])
    }
    let work = Task {
        await inParallel(parts, width: 4) { part in
            do {
                _ = try await queue.release(part)
            } catch let error as TerraScaleError where error.status == 404 || error.status == 405 {
                await inParallel(part, width: 16) { ref in
                    _ = try? await queue.retry(ref, options: QueueRetryOptions(delayMs: 0))
                }
            } catch {
            }
        }
    }
    await work.value
}

private func receiveUntilStopped<T: Codable & Sendable>(
    _ queue: QueueHandle<T>,
    _ options: QueueReceiveOptions,
    ackBatcher: QueueAckBatcher<T>,
    linger: @escaping @Sendable () -> Bool
) async throws -> [QueueMessage<T>] {
    let batch = ackBatcher.takeForReceive()
    let call = Task {
        do {
            let result = try await queue.ackAndReceive(batch, options: options)
            ackBatcher.settleExchange(batch, result: result)
            return result.messages
        } catch {
            ackBatcher.settleExchange(batch, result: nil)
            throw error
        }
    }
    return try await withTaskCancellationHandler {
        try await call.value
    } onCancel: {
        guard linger() else {
            call.cancel()
            return
        }
        Task {
            try? await Task.sleep(nanoseconds: queueConsumeStopGraceNanos)
            call.cancel()
        }
    }
}

func inParallel<E: Sendable>(_ items: [E], width: Int, _ run: @escaping @Sendable (E) async -> Void) async {
    let workers = min(width, items.count)
    await withTaskGroup(of: Void.self) { group in
        for start in 0..<workers {
            group.addTask {
                for index in stride(from: start, to: items.count, by: workers) {
                    await run(items[index])
                }
            }
        }
    }
}

func consumeQueue<T: Codable & Sendable>(
    _ queue: QueueHandle<T>,
    options: QueueConsumeOptions,
    handler: @escaping @Sendable (QueueMessage<T>) async throws -> QueueDecision
) async throws -> QueueConsumeSummary {
    guard options.concurrency >= 1 else {
        throw queueInvalid("concurrency must be at least 1.")
    }
    try requireQueueIntInRange("waitMs", options.waitMs, min: 0, max: terraScaleMaxQueueWaitMs)
    try requireQueueIntInRange(
        "visibilitySeconds",
        options.visibilitySeconds,
        min: 1,
        max: terraScaleMaxQueueVisibilitySeconds
    )
    if let maxMessages = options.maxMessages, maxMessages < 1 {
        throw queueInvalid("maxMessages must be at least 1.")
    }

    let concurrency = options.concurrency
    let waitMs = options.waitMs
    let maxMessages = options.maxMessages ?? Int64.max
    let fallbackVisibility = options.visibilitySeconds ?? terraScaleDefaultQueueVisibilitySeconds

    let coordinator = QueueConsumeCoordinator<T>(concurrency: concurrency, maxMessages: maxMessages)
    let ackBatcher = QueueAckBatcher(queue: queue, coordinator: coordinator, onError: options.onError)
    let leaseExtender: QueueLeaseExtender<T>? = options.autoExtend
        ? QueueLeaseExtender(
            queue: queue,
            visibilitySeconds: options.visibilitySeconds,
            fallbackVisibility: fallbackVisibility,
            coordinator: coordinator,
            onError: options.onError
        )
        : nil
    let extenderTask = leaseExtender.map { ext in
        Task { await ext.run() }
    }

    let workerTasks = (0..<concurrency).map { _ in
        Task {
            while let item = await coordinator.nextWork() {
                let message = item.message
                let activeLease = item.lease
                if let activeLease, activeLease.isLost {
                    leaseExtender?.unregister(activeLease)
                    coordinator.finishWork()
                    continue
                }
                let startNs = DispatchTime.now().uptimeNanoseconds
                var decision: QueueDecision = .ack
                var thrown: Error?
                do {
                    decision = try await handler(message)
                } catch {
                    thrown = error
                }
                let elapsedNs = Int64(DispatchTime.now().uptimeNanoseconds &- startNs)
                if let activeLease {
                    leaseExtender?.unregister(activeLease)
                }

                if activeLease?.isLost != true {
                    if let thrown {
                        coordinator.incrementFailed()
                        options.onHandlerError?(thrown, message.id)
                        let delayMs = queueConsumeRetryDelayFor(options: options, attempt: message.attempt, error: thrown)
                        do {
                            _ = try await queue.retry(
                                id: message.id,
                                lease: message.lease,
                                options: QueueRetryOptions(
                                    delayMs: delayMs > 0 ? delayMs : nil,
                                    error: queueConsumeTruncateErrorText(thrown)
                                )
                            )
                            coordinator.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                if activeLease == nil || activeLease!.markLost() {
                                    coordinator.incrementLeaseLost(1)
                                }
                            } else {
                                options.onError?(error)
                            }
                        } catch {
                        }
                    } else if case let .retry(delayMs) = decision {
                        do {
                            _ = try await queue.retry(
                                id: message.id,
                                lease: message.lease,
                                options: QueueRetryOptions(delayMs: delayMs > 0 ? delayMs : nil)
                            )
                            coordinator.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                if activeLease == nil || activeLease!.markLost() {
                                    coordinator.incrementLeaseLost(1)
                                }
                            } else {
                                options.onError?(error)
                            }
                        } catch {
                        }
                    } else {
                        ackBatcher.enqueue(message.ref)
                    }
                }
                coordinator.finishWork(nanos: elapsedNs)
            }
        }
    }

    await withTaskCancellationHandler {
        await withTaskGroup(of: Void.self) { group in
            for r in 0..<queueConsumeMaxReceivers {
                let extra = r > 0
                let recvWait = extra ? 0 : waitMs
                group.addTask {
                    var failures = 0
                    while !Task.isCancelled {
                        let slot = coordinator.reserveSlots(extra: extra)
                        if slot.shouldExit {
                            return
                        }
                        if slot.limit <= 0 {
                            await coordinator.waitForReceive(extra: extra)
                            continue
                        }
                        let messages: [QueueMessage<T>]
                        do {
                            messages = try await receiveUntilStopped(
                                queue,
                                QueueReceiveOptions(
                                    limit: slot.limit,
                                    waitMs: recvWait,
                                    visibilitySeconds: options.visibilitySeconds
                                ),
                                ackBatcher: ackBatcher,
                            linger: { extra || coordinator.hasBacklog }
                            )
                        } catch is CancellationError {
                            coordinator.releaseRequested(slot.limit)
                            coordinator.requestCancel()
                            return
                        } catch let error as TerraScaleError {
                            if error.kind == .aborted || Task.isCancelled {
                                coordinator.releaseRequested(slot.limit)
                                coordinator.requestCancel()
                                return
                            }
                            if !isTransientReceiveError(error) {
                                coordinator.onFatalError(error, requestedCount: slot.limit)
                                return
                            }
                            coordinator.releaseRequested(slot.limit)
                            options.onError?(error)
                            failures += 1
                            let backoff = min(queueConsumeMaxBackoffMs, queueConsumeMinBackoffMs << min(failures, 6))
                            let wait = max(backoff, Int64(error.retryAfterSeconds ?? 0) * 1000)
                            do {
                                try await Task.sleep(nanoseconds: UInt64(wait) * 1_000_000)
                            } catch {
                                coordinator.requestCancel()
                                return
                            }
                            continue
                        } catch {
                            coordinator.releaseRequested(slot.limit)
                            coordinator.requestCancel()
                            return
                        }
                        failures = 0
                        let items = leaseExtender?.register(messages)
                            ?? messages.map { QueuedConsumeItem(message: $0, lease: nil) }
                        let toRelease = coordinator.onReceiveSuccess(
                            requestedCount: slot.limit,
                            items: items,
                            full: messages.count == slot.limit
                        )
                        if !toRelease.isEmpty {
                            for item in toRelease {
                                if let lease = item.lease {
                                    leaseExtender?.unregister(lease)
                                }
                            }
                            await releaseMessages(queue: queue, messages: toRelease.map { $0.message })
                            return
                        }
                    }
                    coordinator.requestCancel()
                }
            }
        }
    } onCancel: {
        Task {
            coordinator.requestCancel()
        }
    }

    if Task.isCancelled || coordinator.isCancelled {
        let leftover = coordinator.markCancelled()
        if !leftover.isEmpty {
            for item in leftover {
                if let lease = item.lease {
                    leaseExtender?.unregister(lease)
                }
            }
            await releaseMessages(queue: queue, messages: leftover.map { $0.message })
        }
    } else {
        coordinator.finishFetching()
    }

    for wt in workerTasks {
        await wt.value
    }
    leaseExtender?.stop()
    extenderTask?.cancel()
    await extenderTask?.value
    await ackBatcher.flushAndClose()

    let (summary, fatalError) = coordinator.summary()
    if let fatalError {
        throw fatalError
    }
    return summary
}
