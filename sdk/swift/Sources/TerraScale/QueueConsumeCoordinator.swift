import Foundation

final class QueueConsumeCoordinator<T: Codable & Sendable>: @unchecked Sendable {
    private let state = QueueStateLock()
    let concurrency: Int
    let maxMessages: Int64
    let base: Int
    let ceiling: Int

    private var received: Int64 = 0
    private var acknowledged: Int64 = 0
    private var retried: Int64 = 0
    private var failed: Int64 = 0
    private var leaseLost: Int64 = 0
    private var inFlight = 0
    private var requested = 0
    private var stopFetching = false
    private var cancelled = false
    private var backlog = false
    private var handlerNanos: Int64 = 0
    private var fatalError: TerraScaleError?

    private var readyBuffer: [QueuedConsumeItem<T>] = []
    private var readyStart = 0
    private var mainWake: CheckedContinuation<Void, Never>?
    private var extraWake: [CheckedContinuation<Void, Never>] = []
    private var workWaiters: [CheckedContinuation<QueuedConsumeItem<T>?, Never>] = []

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

    private func observeLocked(nanos: Int64) {
        let sample = max(nanos, 1)
        if handlerNanos <= 0 {
            handlerNanos = sample
        } else if sample < handlerNanos {
            handlerNanos = max(handlerNanos - (handlerNanos - sample) / 8, 1)
        } else {
            handlerNanos = handlerNanos + (sample - handlerNanos + 1) / 2
        }
    }

    func incrementAcknowledged(_ n: Int64) { state.run { acknowledged += n } }
    var isCancelled: Bool { state.run { cancelled } }
    var hasBacklog: Bool { state.run { backlog } }
    func incrementRetried() { state.run { retried += 1 } }
    func incrementFailed() { state.run { failed += 1 } }
    func incrementLeaseLost(_ n: Int64) { state.run { leaseLost += n } }

    func reserveSlots(extra: Bool) -> (limit: Int, shouldExit: Bool) {
        state.run {
            let slot = slotLocked(extra: extra)
            requested += slot.limit
            return slot
        }
    }

    private func slotLocked(extra: Bool) -> (limit: Int, shouldExit: Bool) {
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
        return (take, false)
    }

    func waitForReceive(extra: Bool) async {
        await withCheckedContinuation { cont in
            state.run {
                let slot = slotLocked(extra: extra)
                if slot.shouldExit || slot.limit > 0 || Task.isCancelled {
                    cont.resume()
                } else if extra {
                    extraWake.append(cont)
                } else {
                    mainWake?.resume()
                    mainWake = cont
                }
            }
        }
    }

    private func wakeReceivers() {
        if let w = mainWake {
            mainWake = nil
            w.resume()
        }
        if backlog && !extraWake.isEmpty {
            let w = extraWake.removeFirst()
            w.resume()
        }
    }

    private func wakeAll() {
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
        state.run {
            requested -= n
            wakeReceivers()
        }
    }

    func onReceiveSuccess(requestedCount: Int, items: [QueuedConsumeItem<T>], full: Bool) -> [QueuedConsumeItem<T>] {
        state.run {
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
                        let waiter = workWaiters.removeLast()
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
    }

    func onFatalError(_ error: TerraScaleError, requestedCount: Int) {
        state.run {
            requested -= requestedCount
            if fatalError == nil {
                fatalError = error
            }
            stopFetching = true
            cancelled = true
            wakeAll()
            closeWorkWaiters()
        }
    }

    func finishFetching() {
        state.run {
            stopFetching = true
            wakeAll()
            closeWorkWaiters()
        }
    }

    func requestCancel() {
        state.run {
            stopFetching = true
            cancelled = true
            wakeAll()
            closeWorkWaiters()
        }
    }

    func markCancelled() -> [QueuedConsumeItem<T>] {
        state.run {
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
    }

    private enum Next {
        case item(QueuedConsumeItem<T>)
        case stop
        case wait
    }

    private func nextLocked() -> Next {
        if cancelled {
            return .stop
        }
        guard readyCount > 0 else {
            return stopFetching ? .stop : .wait
        }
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
        return .item(item)
    }

    func nextWork() async -> QueuedConsumeItem<T>? {
        switch state.run({ nextLocked() }) {
        case let .item(item):
            return item
        case .stop:
            return nil
        case .wait:
            return await withCheckedContinuation { cont in
                state.run {
                    switch nextLocked() {
                    case let .item(item):
                        cont.resume(returning: item)
                    case .stop:
                        cont.resume(returning: nil)
                    case .wait:
                        workWaiters.append(cont)
                    }
                }
            }
        }
    }

    func finishWork(nanos: Int64? = nil) {
        state.run {
            if let nanos {
                observeLocked(nanos: nanos)
            }
            inFlight -= 1
            if readyCount < terraScaleMaxQueueReceive || readyCount.isMultiple(of: 32) {
                wakeReceivers()
            }
        }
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
        state.run {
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
}
