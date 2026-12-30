import Foundation

let queueConsumeMinBackoffMs: Int64 = 100
let queueConsumeMaxBackoffMs: Int64 = 5_000
private let queueConsumeMaxRetryDelayMs: Int64 = 300_000
private let queueConsumeExtendRetrySeconds: TimeInterval = 1.0
private let queueConsumeMinExtendDelaySeconds: TimeInterval = 0.5
private let queueConsumeAckMaxInFlight = 10
private let queueConsumeAckBatchThreshold = 100
let queueConsumeMaxReceivers = 12
private let queueConsumeMaxAhead = 4_000
private let queueConsumeAheadTimeNanos: Int64 = 500_000_000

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

actor QueueLeaseExtender<T: Codable & Sendable> {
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

    private func wake() {
        sleepGeneration &+= 1
        sleepWakeAt = nil
        sleeperTask?.cancel()
        sleeperTask = nil
        if let w = sleepWaiter {
            sleepWaiter = nil
            w.resume()
        }
    }

    private func wakeIfGeneration(_ gen: UInt64) {
        if sleepGeneration == gen {
            wake()
        }
    }

    private func wakeIfEarlier(than date: Date) {
        if let wakeAt = sleepWakeAt, date < wakeAt {
            wake()
        }
    }

    func register(id: String, lease: String, expiresAt: String) -> ActiveQueueLease {
        let nextAt = computeNextExtendDate(expiresAt: expiresAt, fallbackVisibilitySeconds: fallbackVisibility)
        let active = ActiveQueueLease(
            id: id,
            lease: lease,
            nextExtendAt: nextAt
        )
        leases[id] = active
        wakeIfEarlier(than: nextAt)
        return active
    }

    func unregister(_ active: ActiveQueueLease) {
        active.markDone()
        leases.removeValue(forKey: active.id)
    }

    func stop() {
        stopped = true
        leases.removeAll()
        wake()
    }

    func run() async {
        while !stopped && !Task.isCancelled {
            let now = Date()
            var due: [ActiveQueueLease] = []
            var earliest: Date?
            for active in leases.values {
                if let result = active.claimIfDue(now: now) {
                    if result == now {
                        due.append(active)
                    } else if earliest == nil || result < earliest! {
                        earliest = result
                    }
                }
            }
            for active in due {
                Task { [weak self] in
                    await self?.extendOne(active)
                }
            }
            let sleepSeconds: TimeInterval
            if let earliest {
                sleepSeconds = min(1.0, max(0.05, earliest.timeIntervalSinceNow))
            } else {
                sleepSeconds = 1.0
            }
            let gen = sleepGeneration
            sleepWakeAt = now.addingTimeInterval(sleepSeconds)
            await withCheckedContinuation { cont in
                if stopped || Task.isCancelled || sleepGeneration != gen {
                    sleepWakeAt = nil
                    cont.resume()
                    return
                }
                sleepWaiter = cont
                sleeperTask = Task { [weak self] in
                    do {
                        try await Task.sleep(nanoseconds: UInt64(sleepSeconds * 1_000_000_000.0))
                    } catch {
                        return
                    }
                    await self?.wakeIfGeneration(gen)
                }
            }
        }
        wake()
    }

    private func extendOne(_ active: ActiveQueueLease) async {
        if stopped {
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
            let nextDate = computeNextExtendDate(expiresAt: nextStr, fallbackVisibilitySeconds: fallbackVisibility)
            active.finishExtend(nextDate: nextDate)
            wakeIfEarlier(than: nextDate)
        } catch let error as TerraScaleError {
            if error.code == terraScaleQueueCodeLeaseLost {
                active.finishExtend(nextDate: nil)
                if active.markLostIfNotDone() {
                    await coordinator.incrementLeaseLost(1)
                }
                leases.removeValue(forKey: active.id)
            } else {
                if !stopped {
                    onError?(error)
                }
                let retryAt = Date().addingTimeInterval(queueConsumeExtendRetrySeconds)
                active.finishExtend(nextDate: retryAt)
                wakeIfEarlier(than: retryAt)
            }
        } catch {
            let retryAt = Date().addingTimeInterval(queueConsumeExtendRetrySeconds)
            active.finishExtend(nextDate: retryAt)
            wakeIfEarlier(than: retryAt)
        }
    }
}

actor QueueAckBatcher<T: Codable & Sendable> {
    private let queue: QueueHandle<T>
    private let coordinator: QueueConsumeCoordinator<T>
    private let onError: (@Sendable (TerraScaleError) -> Void)?
    private var pending: [QueueLeaseRef] = []
    private var pendingStart = 0
    private var inFlight = 0
    private var closing = false
    private var idleWaiters: [CheckedContinuation<Void, Never>] = []

    init(
        queue: QueueHandle<T>,
        coordinator: QueueConsumeCoordinator<T>,
        onError: (@Sendable (TerraScaleError) -> Void)?
    ) {
        self.queue = queue
        self.coordinator = coordinator
        self.onError = onError
    }

    private var pendingCount: Int { pending.count - pendingStart }

    func enqueue(_ ref: QueueLeaseRef) {
        pending.append(ref)
        pump()
    }

    func flushAndClose() async {
        closing = true
        pump()
        while inFlight > 0 || pendingCount > 0 {
            await withCheckedContinuation { cont in
                idleWaiters.append(cont)
            }
        }
    }

    private func pump() {
        while pendingCount > 0 && (inFlight == 0 || (inFlight < queueConsumeAckMaxInFlight && (closing || pendingCount >= queueConsumeAckBatchThreshold))) {
            let count = min(pendingCount, terraScaleMaxQueueBatch)
            let batch = Array(pending[pendingStart..<(pendingStart + count)])
            pendingStart += count
            if pendingStart == pending.count {
                pending.removeAll(keepingCapacity: true)
                pendingStart = 0
            } else if pendingStart > 64 && pendingStart * 2 >= pending.count {
                pending.removeFirst(pendingStart)
                pendingStart = 0
            }
            inFlight += 1
            Task { [weak self] in
                await self?.sendBatch(batch)
            }
        }
    }

    private func sendBatch(_ batch: [QueueLeaseRef]) async {
        do {
            let response = try await queue.ackBatch(batch)
            await coordinator.incrementAcknowledged(Int64(response.acknowledged))
            if !response.lost.isEmpty {
                await coordinator.incrementLeaseLost(Int64(response.lost.count))
            }
        } catch let error as TerraScaleError {
            if error.code == terraScaleQueueCodeLeaseLost {
                await coordinator.incrementLeaseLost(Int64(batch.count))
            } else {
                onError?(error)
            }
        } catch {
        }
        inFlight -= 1
        pump()
        if inFlight == 0 && pendingCount == 0 {
            let waiters = idleWaiters
            idleWaiters.removeAll()
            for w in waiters {
                w.resume()
            }
        }
    }
}

struct QueuedConsumeItem<T: Codable & Sendable>: Sendable {
    let message: QueueMessage<T>
    let lease: ActiveQueueLease?
}

actor QueueConsumeCoordinator<T: Codable & Sendable> {
    let concurrency: Int
    let maxMessages: Int64
    let base: Int
    let ceiling: Int

    var received: Int64 = 0
    var acknowledged: Int64 = 0
    var retried: Int64 = 0
    var failed: Int64 = 0
    var leaseLost: Int64 = 0
    var inFlight = 0
    var requested = 0
    var stopFetching = false
    var cancelled = false
    var backlog = false
    var handlerNanos: Int64 = 0
    var fatalError: TerraScaleError?

    var readyBuffer: [QueuedConsumeItem<T>] = []
    var readyStart = 0
    var mainWake: CheckedContinuation<Void, Never>?
    var extraWake: [CheckedContinuation<Void, Never>] = []
    var workWaiters: [CheckedContinuation<QueuedConsumeItem<T>?, Never>] = []

    init(concurrency: Int, maxMessages: Int64) {
        self.concurrency = concurrency
        self.maxMessages = maxMessages
        self.base = concurrency + min(concurrency, terraScaleMaxQueueReceive)
        self.ceiling = max(self.base, queueConsumeMaxAhead)
    }

    private var readyCount: Int { readyBuffer.count - readyStart }

    private func capacity() -> Int {
        if handlerNanos <= 0 || ceiling == base {
            return base
        }
        let ahead = (Int64(concurrency) * queueConsumeAheadTimeNanos) / handlerNanos
        return Int(min(max(ahead, Int64(base)), Int64(ceiling)))
    }

    func observeHandler(nanos: Int64) {
        let sample = max(nanos, 1)
        if handlerNanos <= 0 {
            handlerNanos = sample
        } else if sample < handlerNanos {
            handlerNanos = max(handlerNanos - (handlerNanos - sample) / 8, 1)
        } else {
            handlerNanos = handlerNanos + (sample - handlerNanos + 1) / 2
        }
    }

    func incrementAcknowledged(_ n: Int64) { acknowledged += n }
    func incrementRetried() { retried += 1 }
    func incrementFailed() { failed += 1 }
    func incrementLeaseLost(_ n: Int64) { leaseLost += n }

    func reserveSlots(extra: Bool) -> (limit: Int, shouldExit: Bool) {
        if stopFetching || cancelled {
            return (0, true)
        }
        if received >= maxMessages {
            stopFetching = true
            wakeAll()
            closeWorkWaiters()
            return (0, true)
        }
        if extra && !backlog {
            return (0, false)
        }
        let held = requested + readyCount + inFlight
        let cap = capacity()
        var take = min(terraScaleMaxQueueReceive, cap - held)
        if maxMessages != Int64.max {
            let remaining = maxMessages - (received + Int64(requested))
            if remaining < Int64(take) {
                take = Int(remaining)
            }
        }
        if take <= 0 {
            return (0, false)
        }
        let threshold = min(terraScaleMaxQueueReceive, (cap + 1) / 2)
        if held > 0 && take < threshold {
            if maxMessages == Int64.max {
                return (0, false)
            }
            let remaining = maxMessages - (received + Int64(requested))
            if remaining >= Int64(threshold) {
                return (0, false)
            }
        }
        requested += take
        return (take, false)
    }

    func waitForReceive(extra: Bool) async {
        if stopFetching || cancelled || Task.isCancelled { return }
        await withCheckedContinuation { cont in
            if stopFetching || cancelled || Task.isCancelled {
                cont.resume()
            } else if extra {
                extraWake.append(cont)
            } else {
                if let prev = mainWake {
                    prev.resume()
                }
                mainWake = cont
            }
        }
    }

    func wakeReceivers() {
        if let w = mainWake {
            mainWake = nil
            w.resume()
        }
        if backlog && !extraWake.isEmpty {
            let w = extraWake.removeFirst()
            w.resume()
        }
    }

    func wakeAll() {
        if let w = mainWake {
            mainWake = nil
            w.resume()
        }
        let extras = extraWake
        extraWake.removeAll()
        for w in extras {
            w.resume()
        }
    }

    func releaseRequested(_ n: Int) {
        requested -= n
        wakeReceivers()
    }

    func onReceiveSuccess(requestedCount: Int, items: [QueuedConsumeItem<T>], full: Bool) -> [QueuedConsumeItem<T>] {
        requested -= requestedCount
        backlog = full
        if cancelled {
            wakeAll()
            closeWorkWaiters()
            return items
        }
        if !items.isEmpty {
            received += Int64(items.count)
            for item in items {
                if !workWaiters.isEmpty {
                    let waiter = workWaiters.removeFirst()
                    inFlight += 1
                    waiter.resume(returning: item)
                } else {
                    readyBuffer.append(item)
                }
            }
            if received >= maxMessages {
                stopFetching = true
                wakeAll()
                closeWorkWaiters()
                return []
            }
        }
        wakeReceivers()
        return []
    }

    func onFatalError(_ error: TerraScaleError, requestedCount: Int) {
        requested -= requestedCount
        if fatalError == nil {
            fatalError = error
        }
        stopFetching = true
        cancelled = true
        wakeAll()
        closeWorkWaiters()
    }

    func finishFetching() {
        stopFetching = true
        wakeAll()
        closeWorkWaiters()
    }

    func requestCancel() {
        stopFetching = true
        cancelled = true
        wakeAll()
        closeWorkWaiters()
    }

    func markCancelled() -> [QueuedConsumeItem<T>] {
        stopFetching = true
        cancelled = true
        wakeAll()
        closeWorkWaiters()
        guard readyStart < readyBuffer.count else { return [] }
        let leftover = Array(readyBuffer[readyStart...])
        readyBuffer.removeAll(keepingCapacity: false)
        readyStart = 0
        return leftover
    }

    func nextWork() async -> QueuedConsumeItem<T>? {
        if cancelled {
            return nil
        }
        if readyCount > 0 {
            let item = readyBuffer[readyStart]
            readyStart += 1
            if readyStart == readyBuffer.count {
                readyBuffer.removeAll(keepingCapacity: true)
                readyStart = 0
            } else if readyStart > 64 && readyStart * 2 >= readyBuffer.count {
                readyBuffer.removeFirst(readyStart)
                readyStart = 0
            }
            inFlight += 1
            return item
        }
        if stopFetching {
            return nil
        }
        return await withCheckedContinuation { cont in
            if cancelled || stopFetching {
                cont.resume(returning: nil)
            } else {
                workWaiters.append(cont)
            }
        }
    }

    func finishWork() {
        inFlight -= 1
        wakeReceivers()
    }

    private func closeWorkWaiters() {
        if readyCount > 0 && !cancelled {
            return
        }
        let waiters = workWaiters
        workWaiters.removeAll()
        for w in waiters {
            w.resume(returning: nil)
        }
    }

    func summary() -> (QueueConsumeSummary, TerraScaleError?) {
        (
            QueueConsumeSummary(
                received: received,
                acknowledged: acknowledged,
                retried: retried,
                failed: failed,
                leaseLost: leaseLost
            ),
            fatalError
        )
    }
}
