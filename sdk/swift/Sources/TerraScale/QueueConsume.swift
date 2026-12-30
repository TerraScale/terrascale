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
    guard !messages.isEmpty else { return }
    let workers = min(4, messages.count)
    await withTaskGroup(of: Void.self) { group in
        for start in 0..<workers {
            group.addTask {
                var i = start
                while i < messages.count {
                    let msg = messages[i]
                    _ = try? await queue.retry(id: msg.id, lease: msg.lease, options: QueueRetryOptions(delayMs: 0))
                    i += workers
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
                    await leaseExtender?.unregister(activeLease)
                    await coordinator.finishWork()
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
                await coordinator.observeHandler(nanos: elapsedNs)
                if let activeLease {
                    await leaseExtender?.unregister(activeLease)
                }

                if activeLease?.isLost != true {
                    if let thrown {
                        await coordinator.incrementFailed()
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
                            await coordinator.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                if activeLease == nil || activeLease!.markLost() {
                                    await coordinator.incrementLeaseLost(1)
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
                            await coordinator.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                if activeLease == nil || activeLease!.markLost() {
                                    await coordinator.incrementLeaseLost(1)
                                }
                            } else {
                                options.onError?(error)
                            }
                        } catch {
                        }
                    } else {
                        await ackBatcher.enqueue(message.ref)
                    }
                }
                await coordinator.finishWork()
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
                        let slot = await coordinator.reserveSlots(extra: extra)
                        if slot.shouldExit {
                            return
                        }
                        if slot.limit <= 0 {
                            await coordinator.waitForReceive(extra: extra)
                            continue
                        }
                        let messages: [QueueMessage<T>]
                        do {
                            messages = try await queue.receive(
                                options: QueueReceiveOptions(
                                    limit: slot.limit,
                                    waitMs: recvWait,
                                    visibilitySeconds: options.visibilitySeconds
                                )
                            )
                        } catch is CancellationError {
                            await coordinator.releaseRequested(slot.limit)
                            await coordinator.requestCancel()
                            return
                        } catch let error as TerraScaleError {
                            if error.kind == .aborted || Task.isCancelled {
                                await coordinator.releaseRequested(slot.limit)
                                await coordinator.requestCancel()
                                return
                            }
                            if !isTransientReceiveError(error) {
                                await coordinator.onFatalError(error, requestedCount: slot.limit)
                                return
                            }
                            await coordinator.releaseRequested(slot.limit)
                            options.onError?(error)
                            failures += 1
                            let backoff = min(queueConsumeMaxBackoffMs, queueConsumeMinBackoffMs << min(failures, 6))
                            let wait = max(backoff, Int64(error.retryAfterSeconds ?? 0) * 1000)
                            do {
                                try await Task.sleep(nanoseconds: UInt64(wait) * 1_000_000)
                            } catch {
                                await coordinator.requestCancel()
                                return
                            }
                            continue
                        } catch {
                            await coordinator.releaseRequested(slot.limit)
                            await coordinator.requestCancel()
                            return
                        }
                        failures = 0
                        var items: [QueuedConsumeItem<T>] = []
                        items.reserveCapacity(messages.count)
                        for msg in messages {
                            let active = await leaseExtender?.register(id: msg.id, lease: msg.lease, expiresAt: msg.expiresAt)
                            items.append(QueuedConsumeItem(message: msg, lease: active))
                        }
                        let toRelease = await coordinator.onReceiveSuccess(
                            requestedCount: slot.limit,
                            items: items,
                            full: messages.count == slot.limit
                        )
                        if !toRelease.isEmpty {
                            for item in toRelease {
                                if let lease = item.lease {
                                    await leaseExtender?.unregister(lease)
                                }
                            }
                            await releaseMessages(queue: queue, messages: toRelease.map { $0.message })
                            return
                        }
                    }
                    await coordinator.requestCancel()
                }
            }
        }
    } onCancel: {
        Task {
            await coordinator.requestCancel()
        }
    }

    if Task.isCancelled {
        let leftover = await coordinator.markCancelled()
        if !leftover.isEmpty {
            for item in leftover {
                if let lease = item.lease {
                    await leaseExtender?.unregister(lease)
                }
            }
            await releaseMessages(queue: queue, messages: leftover.map { $0.message })
        }
    } else {
        await coordinator.finishFetching()
    }

    for wt in workerTasks {
        await wt.value
    }
    await leaseExtender?.stop()
    extenderTask?.cancel()
    await extenderTask?.value
    await ackBatcher.flushAndClose()

    let (summary, fatalError) = await coordinator.summary()
    if let fatalError {
        throw fatalError
    }
    return summary
}
