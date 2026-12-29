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

private let minBackoffMs: Int64 = 250
private let maxBackoffMs: Int64 = 30_000
private let maxRetryDelayMs: Int64 = 300_000
private let extendRetryMs: Int64 = 2_000
private let minExtendDelayMs: Int64 = 500

private func defaultRetryDelayMs(attempt: Int) -> Int64 {
    let shift = min(max(attempt - 1, 0), 16)
    return min(maxRetryDelayMs, Int64(1000) << shift)
}

private func retryDelayFor(options: QueueConsumeOptions, attempt: Int, error: Error) -> Int64 {
    let value = options.fixedRetryDelayMs
        ?? options.retryDelayMs?(attempt, error)
        ?? defaultRetryDelayMs(attempt: attempt)
    return value > 0 ? value : 0
}

private func truncateErrorText(_ error: Error) -> String {
    let raw = String(describing: error)
    let text = raw.isEmpty ? "handler_error" : raw
    if text.count > terraScaleMaxQueueErrorLength {
        return String(text.prefix(terraScaleMaxQueueErrorLength))
    }
    return text
}

private func computeExtendDelayMs(expiresAt: String, fallbackVisibilitySeconds: Int) -> Int64 {
    let remainingMs: Int64
    if let parsed = parseISO8601Date(expiresAt) {
        remainingMs = Int64(parsed.timeIntervalSinceNow * 1000.0)
    } else {
        remainingMs = Int64(fallbackVisibilitySeconds) * 1000
    }
    return max(minExtendDelayMs, remainingMs / 2)
}

private actor ConsumeState {
    var received: Int64 = 0
    var acknowledged: Int64 = 0
    var retried: Int64 = 0
    var failed: Int64 = 0
    var leaseLost: Int64 = 0
    var inFlight = 0
    var slotWaiters: [CheckedContinuation<Void, Never>] = []

    func incrementReceived(_ count: Int) {
        received += Int64(count)
    }

    func incrementAcknowledged(_ count: Int64) {
        acknowledged += count
    }

    func incrementRetried() {
        retried += 1
    }

    func incrementFailed() {
        failed += 1
    }

    func incrementLeaseLost(_ count: Int64 = 1) {
        leaseLost += count
    }

    func enterBatch(_ count: Int) {
        received += Int64(count)
        inFlight += count
    }

    func snapshotCounts() -> (received: Int64, inFlight: Int) {
        (received, inFlight)
    }

    func enterHandler() {
        inFlight += 1
    }

    func exitHandler() {
        inFlight -= 1
        if !slotWaiters.isEmpty {
            let waiter = slotWaiters.removeFirst()
            waiter.resume()
        }
    }

    func waitForSlot(limit: Int) async {
        while inFlight >= limit {
            await withCheckedContinuation { continuation in
                slotWaiters.append(continuation)
            }
        }
    }

    func summary() -> QueueConsumeSummary {
        QueueConsumeSummary(
            received: received,
            acknowledged: acknowledged,
            retried: retried,
            failed: failed,
            leaseLost: leaseLost
        )
    }
}

private actor AckBatcher<T: Codable & Sendable> {
    private let queue: QueueHandle<T>
    private let concurrency: Int
    private let state: ConsumeState
    private let onError: (@Sendable (TerraScaleError) -> Void)?
    private var pending: [QueueLeaseRef] = []
    private var running = false
    private var waiters: [CheckedContinuation<Void, Never>] = []

    init(
        queue: QueueHandle<T>,
        concurrency: Int,
        state: ConsumeState,
        onError: (@Sendable (TerraScaleError) -> Void)?
    ) {
        self.queue = queue
        self.concurrency = concurrency
        self.state = state
        self.onError = onError
    }

    func enqueue(_ ref: QueueLeaseRef, hasOtherInFlight: Bool) {
        pending.append(ref)
        if !running {
            running = true
            let shouldYield = concurrency > 1 && hasOtherInFlight && pending.count < terraScaleMaxQueueBatch
            Task.detached { [weak self] in
                if shouldYield {
                    await Task.yield()
                }
                await self?.drainLoop()
            }
        }
    }

    func flushAndWait() async {
        if running {
            await withCheckedContinuation { continuation in
                waiters.append(continuation)
            }
        }
        if !pending.isEmpty {
            await drainNow()
        }
    }

    private func drainLoop() async {
        await drainNow()
        running = false
        let currentWaiters = waiters
        waiters.removeAll()
        for waiter in currentWaiters {
            waiter.resume()
        }
    }

    private func drainNow() async {
        while !pending.isEmpty {
            let count = min(pending.count, terraScaleMaxQueueBatch)
            let batch = Array(pending.prefix(count))
            pending.removeFirst(count)
            do {
                let response = try await queue.ackBatch(batch)
                await state.incrementAcknowledged(Int64(response.acknowledged))
                if !response.lost.isEmpty {
                    await state.incrementLeaseLost(Int64(response.lost.count))
                }
            } catch let error as TerraScaleError {
                if error.code == terraScaleQueueCodeLeaseLost {
                    await state.incrementLeaseLost(Int64(batch.count))
                } else {
                    onError?(error)
                }
            } catch {
            }
        }
    }
}

private actor ActiveTaskTracker {
    private var finished: [UInt64] = []

    func markFinished(_ id: UInt64) {
        finished.append(id)
    }

    func takeFinished() -> [UInt64] {
        if finished.isEmpty {
            return []
        }
        let copy = finished
        finished.removeAll(keepingCapacity: true)
        return copy
    }
}

private final class LeaseLostFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var lost = false

    func markLost() {
        lock.lock()
        lost = true
        lock.unlock()
    }

    var isLost: Bool {
        lock.lock()
        defer { lock.unlock() }
        return lost
    }
}

func consumeQueue<T: Codable & Sendable>(
    _ queue: QueueHandle<T>,
    options: QueueConsumeOptions,
    handler: @escaping @Sendable (QueueMessage<T>) async throws -> QueueDecision
) async throws -> QueueConsumeSummary {
    try requireQueueIntInRange("concurrency", options.concurrency, min: 1, max: terraScaleMaxQueueReceive)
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
    let state = ConsumeState()
    let ackBatcher = AckBatcher(
        queue: queue,
        concurrency: concurrency,
        state: state,
        onError: options.onError
    )

    var fatalError: TerraScaleError?
    var backoffMs = minBackoffMs
    var activeTasks: [UInt64: Task<Void, Never>] = [:]
    var nextTaskID: UInt64 = 1
    let tracker = ActiveTaskTracker()

    while !Task.isCancelled {
        let counts = await state.snapshotCounts()
        if counts.received >= maxMessages {
            break
        }
        let finished = await tracker.takeFinished()
        for id in finished {
            activeTasks.removeValue(forKey: id)
        }
        await state.waitForSlot(limit: concurrency)
        if Task.isCancelled {
            break
        }
        let afterWait = await state.snapshotCounts()
        let roomLong = min(Int64(concurrency - afterWait.inFlight), maxMessages - afterWait.received)
        if roomLong <= 0 {
            continue
        }
        let messages: [QueueMessage<T>]
        do {
            messages = try await queue.receive(
                options: QueueReceiveOptions(
                    limit: Int(roomLong),
                    waitMs: waitMs,
                    visibilitySeconds: options.visibilitySeconds
                )
            )
        } catch is CancellationError {
            break
        } catch let error as TerraScaleError {
            if error.kind == .aborted || Task.isCancelled {
                break
            }
            if !error.isRetryable {
                fatalError = error
                break
            }
            options.onError?(error)
            let wait = max(backoffMs, Int64(error.retryAfterSeconds ?? 0) * 1000)
            backoffMs = min(maxBackoffMs, backoffMs * 2)
            do {
                try await Task.sleep(nanoseconds: UInt64(wait) * 1_000_000)
            } catch {
                break
            }
            continue
        }

        backoffMs = minBackoffMs
        await state.enterBatch(messages.count)
        let batchHasOthers = messages.count > 1
        for message in messages {
            let taskID = nextTaskID
            nextTaskID &+= 1
            let task = Task.detached {
                let lostFlag = LeaseLostFlag()
                let extender: Task<Void, Never>?
                if options.autoExtend {
                    let initialExpires = message.expiresAt
                    let vis = options.visibilitySeconds
                    let onErr = options.onError
                    extender = Task.detached {
                        var expiresAt = initialExpires
                        while !Task.isCancelled {
                            let delayMs = computeExtendDelayMs(
                                expiresAt: expiresAt,
                                fallbackVisibilitySeconds: fallbackVisibility
                            )
                            do {
                                try await Task.sleep(nanoseconds: UInt64(delayMs) * 1_000_000)
                            } catch {
                                return
                            }
                            do {
                                let extended = try await queue.extend(
                                    id: message.id,
                                    lease: message.lease,
                                    options: vis.map { QueueExtendOptions(visibilitySeconds: $0) }
                                )
                                expiresAt = extended.expiresAt
                                    ?? formatISO8601(Date().addingTimeInterval(Double(delayMs * 2) / 1000.0))
                            } catch let error as TerraScaleError {
                                if error.code == terraScaleQueueCodeLeaseLost {
                                    lostFlag.markLost()
                                    await state.incrementLeaseLost(1)
                                    return
                                }
                                onErr?(error)
                                expiresAt = formatISO8601(Date().addingTimeInterval(Double(extendRetryMs * 2) / 1000.0))
                            } catch {
                                return
                            }
                        }
                    }
                } else {
                    extender = nil
                }

                var decision: QueueDecision = .ack
                var thrown: Error?
                do {
                    decision = try await handler(message)
                } catch {
                    thrown = error
                }
                extender?.cancel()
                await extender?.value

                if !lostFlag.isLost {
                    if let thrown {
                        await state.incrementFailed()
                        options.onHandlerError?(thrown, message.id)
                        let delayMs = retryDelayFor(options: options, attempt: message.attempt, error: thrown)
                        do {
                            _ = try await queue.retry(
                                id: message.id,
                                lease: message.lease,
                                options: QueueRetryOptions(
                                    delayMs: delayMs > 0 ? delayMs : nil,
                                    error: truncateErrorText(thrown)
                                )
                            )
                            await state.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                await state.incrementLeaseLost(1)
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
                            await state.incrementRetried()
                        } catch let error as TerraScaleError {
                            if error.code == terraScaleQueueCodeLeaseLost {
                                await state.incrementLeaseLost(1)
                            } else {
                                options.onError?(error)
                            }
                        } catch {
                        }
                    } else {
                        await ackBatcher.enqueue(message.ref, hasOtherInFlight: batchHasOthers)
                    }
                }
                await state.exitHandler()
                await tracker.markFinished(taskID)
            }
            activeTasks[taskID] = task
        }
    }

    for task in activeTasks.values {
        await task.value
    }
    await ackBatcher.flushAndWait()

    if let fatalError {
        throw fatalError
    }
    return await state.summary()
}
