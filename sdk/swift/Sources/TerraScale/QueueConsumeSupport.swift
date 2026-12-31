import Foundation

let queueConsumeMinBackoffMs: Int64 = 100
let queueConsumeMaxBackoffMs: Int64 = 5_000
private let queueConsumeMaxRetryDelayMs: Int64 = 300_000
private let queueConsumeExtendRetrySeconds: TimeInterval = 1.0
private let queueConsumeMinExtendDelaySeconds: TimeInterval = 0.5
private let queueConsumeAckMaxInFlight = 10
private let queueConsumeAckBatchThreshold = terraScaleMaxQueueBatch
let queueConsumeStopGraceNanos: UInt64 = 2_000_000_000
let queueConsumeMaxReceivers = 12
let queueConsumeMaxAhead = 4_000
let queueConsumeAheadTimeNanos: Int64 = 500_000_000

private func defaultRetryDelayMs(attempt: Int) -> Int64 {
    let shift = min(max(attempt - 1, 0), 16)
    return min(queueConsumeMaxRetryDelayMs, Int64(1000) << shift)
}

func queueConsumeRetryDelayFor(options: QueueConsumeOptions, attempt: Int, error: Error) -> Int64 {
    let value = options.fixedRetryDelayMs
        ?? options.retryDelayMs?(attempt, error)
        ?? defaultRetryDelayMs(attempt: attempt)
    return value > 0 ? value : 0
}

func queueConsumeTruncateErrorText(_ error: Error) -> String {
    let raw = String(describing: error)
    let text = raw.isEmpty ? "handler_error" : raw
    if text.count > terraScaleMaxQueueErrorLength {
        return String(text.prefix(terraScaleMaxQueueErrorLength))
    }
    return text
}

private func computeNextExtendDate(expiresAt: String, fallbackVisibilitySeconds: Int) -> Date {
    let now = Date()
    let remaining: TimeInterval
    if let parsed = parseISO8601Date(expiresAt) {
        remaining = parsed.timeIntervalSince(now)
    } else {
        remaining = TimeInterval(fallbackVisibilitySeconds)
    }
    return now.addingTimeInterval(max(queueConsumeMinExtendDelaySeconds, remaining / 2.0))
}

struct QueueStateLock: @unchecked Sendable {
    private let lock = NSLock()

    func run<R>(_ body: () throws -> R) rethrows -> R {
        lock.lock()
        defer { lock.unlock() }
        return try body()
    }
}

final class ActiveQueueLease: @unchecked Sendable {
    private let lock = NSLock()
    let id: String
    let lease: String
    private var nextExtendValue: Date
    private var extendingValue = false
    private var doneValue = false
    private var lostValue = false

    init(id: String, lease: String, nextExtendAt: Date) {
        self.id = id
        self.lease = lease
        self.nextExtendValue = nextExtendAt
    }

    var isLost: Bool {
        lock.lock()
        defer { lock.unlock() }
        return lostValue
    }

    func markLost() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if lostValue { return false }
        lostValue = true
        return true
    }

    func markLostIfNotDone() -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if doneValue || lostValue { return false }
        lostValue = true
        return true
    }

    var isDone: Bool {
        lock.lock()
        defer { lock.unlock() }
        return doneValue
    }

    func markDone() {
        lock.lock()
        doneValue = true
        lock.unlock()
    }

    func claimIfDue(now: Date) -> Date? {
        lock.lock()
        defer { lock.unlock() }
        if doneValue || lostValue || extendingValue { return nil }
        if nextExtendValue <= now {
            extendingValue = true
            return now
        }
        return nextExtendValue
    }

    func finishExtend(nextDate: Date?) {
        lock.lock()
        extendingValue = false
        if let nextDate, !doneValue {
            nextExtendValue = nextDate
        }
        lock.unlock()
    }
}

final class QueueLeaseExtender<T: Codable & Sendable>: @unchecked Sendable {
    private let state = QueueStateLock()
    private let queue: QueueHandle<T>
    private let visibilitySeconds: Int?
    private let fallbackVisibility: Int
    private let coordinator: QueueConsumeCoordinator<T>
    private let onError: (@Sendable (TerraScaleError) -> Void)?
    private var leases: [String: ActiveQueueLease] = [:]
    private var stopped = false
    private var sleepGeneration: UInt64 = 0
    private var sleepWakeAt: Date?
    private var sleepWaiter: CheckedContinuation<Void, Never>?
    private var sleeperTask: Task<Void, Never>?

    init(
        queue: QueueHandle<T>,
        visibilitySeconds: Int?,
        fallbackVisibility: Int,
        coordinator: QueueConsumeCoordinator<T>,
        onError: (@Sendable (TerraScaleError) -> Void)?
    ) {
        self.queue = queue
        self.visibilitySeconds = visibilitySeconds
        self.fallbackVisibility = fallbackVisibility
        self.coordinator = coordinator
        self.onError = onError
    }

    private func wakeLocked() {
        sleepGeneration &+= 1
        sleepWakeAt = nil
        sleeperTask?.cancel()
        sleeperTask = nil
        if let w = sleepWaiter {
            sleepWaiter = nil
            w.resume()
        }
    }

    private func wakeLocked(ifEarlierThan date: Date) {
        if let wakeAt = sleepWakeAt, date < wakeAt {
            wakeLocked()
        }
    }

    private func wakeIfGeneration(_ gen: UInt64) {
        state.run {
            if sleepGeneration == gen {
                wakeLocked()
            }
        }
    }

    func register(_ messages: [QueueMessage<T>]) -> [QueuedConsumeItem<T>] {
        var expiresAt = ""
        var nextAt = Date.distantFuture
        var earliest = Date.distantFuture
        let items = messages.map { message -> QueuedConsumeItem<T> in
            if message.expiresAt != expiresAt || expiresAt.isEmpty {
                expiresAt = message.expiresAt
                nextAt = computeNextExtendDate(expiresAt: expiresAt, fallbackVisibilitySeconds: fallbackVisibility)
                earliest = min(earliest, nextAt)
            }
            return QueuedConsumeItem(
                message: message,
                lease: ActiveQueueLease(id: message.id, lease: message.lease, nextExtendAt: nextAt)
            )
        }
        state.run {
            for item in items {
                leases[item.message.id] = item.lease
            }
            wakeLocked(ifEarlierThan: earliest)
        }
        return items
    }

    func unregister(_ active: ActiveQueueLease) {
        active.markDone()
        state.run { if leases[active.id] === active { leases.removeValue(forKey: active.id) } }
    }

    func stop() {
        state.run {
            stopped = true
            leases.removeAll()
            wakeLocked()
        }
    }

    func run() async {
        while true {
            let now = Date()
            var due: [ActiveQueueLease] = []
            var earliest: Date?
            let gen: UInt64? = state.run {
                if stopped || Task.isCancelled { return nil }
                for active in leases.values {
                    if let result = active.claimIfDue(now: now) {
                        if result == now {
                            due.append(active)
                        } else if earliest == nil || result < earliest! {
                            earliest = result
                        }
                    }
                }
                return sleepGeneration
            }
            guard let gen else { break }
            if !due.isEmpty {
                await inParallel(due, width: 16) { active in
                    await self.extendOne(active)
                }
                continue
            }
            let sleepSeconds: TimeInterval
            if let earliest {
                sleepSeconds = min(1.0, max(0.05, earliest.timeIntervalSinceNow))
            } else {
                sleepSeconds = 1.0
            }
            await withCheckedContinuation { cont in
                state.run {
                    if stopped || Task.isCancelled || sleepGeneration != gen {
                        cont.resume()
                        return
                    }
                    sleepWakeAt = now.addingTimeInterval(sleepSeconds)
                    sleepWaiter = cont
                    sleeperTask = Task { [weak self] in
                        do {
                            try await Task.sleep(nanoseconds: UInt64(sleepSeconds * 1_000_000_000.0))
                        } catch {
                            return
                        }
                        self?.wakeIfGeneration(gen)
                    }
                }
            }
        }
        state.run { wakeLocked() }
    }

    private func finish(_ active: ActiveQueueLease, nextDate: Date) {
        active.finishExtend(nextDate: nextDate)
        state.run { wakeLocked(ifEarlierThan: nextDate) }
    }

    private func extendOne(_ active: ActiveQueueLease) async {
        if active.isDone || Task.isCancelled || state.run({ stopped }) {
            active.finishExtend(nextDate: nil)
            return
        }
        do {
            let extended = try await queue.extend(
                id: active.id,
                lease: active.lease,
                options: visibilitySeconds.map { QueueExtendOptions(visibilitySeconds: $0) }
            )
            let nextStr = extended.expiresAt
                ?? formatISO8601(Date().addingTimeInterval(TimeInterval(fallbackVisibility)))
            finish(active, nextDate: computeNextExtendDate(expiresAt: nextStr, fallbackVisibilitySeconds: fallbackVisibility))
        } catch let error as TerraScaleError {
            if error.code == terraScaleQueueCodeLeaseLost {
                active.finishExtend(nextDate: nil)
                if active.markLostIfNotDone() {
                    coordinator.incrementLeaseLost(1)
                }
                state.run { if leases[active.id] === active { leases.removeValue(forKey: active.id) } }
            } else {
                if !state.run({ stopped }) {
                    onError?(error)
                }
                finish(active, nextDate: Date().addingTimeInterval(queueConsumeExtendRetrySeconds))
            }
        } catch {
            finish(active, nextDate: Date().addingTimeInterval(queueConsumeExtendRetrySeconds))
        }
    }
}

final class QueueAckBatcher<T: Codable & Sendable>: @unchecked Sendable {
    private let state = QueueStateLock()
    private let queue: QueueHandle<T>
    private let coordinator: QueueConsumeCoordinator<T>
    private let onError: (@Sendable (TerraScaleError) -> Void)?
    private var pending: [QueueLeaseRef] = []
    private var inFlight = 0
    private var closing = false
    private var exchangeEnabled = true
    private var idleWaiter: CheckedContinuation<Void, Never>?

    init(
        queue: QueueHandle<T>,
        coordinator: QueueConsumeCoordinator<T>,
        onError: (@Sendable (TerraScaleError) -> Void)?
    ) {
        self.queue = queue
        self.coordinator = coordinator
        self.onError = onError
    }

    func enqueue(_ ref: QueueLeaseRef) {
        let batch: [QueueLeaseRef]? = state.run {
            pending.append(ref)
            return takeLocked()
        }
        if let batch {
            start(batch)
        }
    }

    func takeForReceive() -> [QueueLeaseRef] {
        state.run {
            guard exchangeEnabled, !pending.isEmpty else { return [] }
            return drainLocked()
        }
    }

    func settleExchange(_ batch: [QueueLeaseRef], result: QueueExchange<T>?) {
        guard !batch.isEmpty else { return }
        if let result, result.acknowledged + result.lost.count == batch.count {
            coordinator.incrementAcknowledged(Int64(result.acknowledged))
            if !result.lost.isEmpty { coordinator.incrementLeaseLost(Int64(result.lost.count)) }
            return
        }
        let next = state.run {
            if result != nil { exchangeEnabled = false }
            pending.append(contentsOf: batch)
            return takeLocked()
        }
        if let next { start(next) }
    }

    func flushAndClose() async {
        while let batch = state.run({ () -> [QueueLeaseRef]? in
            closing = true
            return takeLocked()
        }) {
            start(batch)
        }
        await withCheckedContinuation { cont in
            state.run {
                if inFlight == 0 && pending.isEmpty {
                    cont.resume()
                } else {
                    idleWaiter = cont
                }
            }
        }
    }

    private func takeLocked() -> [QueueLeaseRef]? {
        guard !pending.isEmpty,
              inFlight == 0 || (inFlight < queueConsumeAckMaxInFlight && (closing || pending.count >= queueConsumeAckBatchThreshold))
        else {
            return nil
        }
        inFlight += 1
        return drainLocked()
    }

    private func drainLocked() -> [QueueLeaseRef] {
        if pending.count <= terraScaleMaxQueueBatch {
            let batch = pending
            pending = []
            pending.reserveCapacity(terraScaleMaxQueueBatch)
            return batch
        }
        let batch = Array(pending.prefix(terraScaleMaxQueueBatch))
        pending.removeFirst(terraScaleMaxQueueBatch)
        return batch
    }

    private func start(_ first: [QueueLeaseRef]) {
        Task {
            var next: [QueueLeaseRef]? = first
            while let batch = next {
                await sendBatch(batch)
                next = state.run {
                    inFlight -= 1
                    if let batch = takeLocked() {
                        return batch
                    }
                    if inFlight == 0 && pending.isEmpty, let waiter = idleWaiter {
                        idleWaiter = nil
                        waiter.resume()
                    }
                    return nil
                }
            }
        }
    }

    private func sendBatch(_ batch: [QueueLeaseRef]) async {
        do {
            let response = try await queue.ackBatch(batch)
            coordinator.incrementAcknowledged(Int64(response.acknowledged))
            if !response.lost.isEmpty {
                coordinator.incrementLeaseLost(Int64(response.lost.count))
            }
        } catch let error as TerraScaleError {
            if error.code == terraScaleQueueCodeLeaseLost {
                coordinator.incrementLeaseLost(Int64(batch.count))
            } else {
                onError?(error)
            }
        } catch {
        }
    }
}

struct QueuedConsumeItem<T: Codable & Sendable>: Sendable {
    let message: QueueMessage<T>
    let lease: ActiveQueueLease?
}
