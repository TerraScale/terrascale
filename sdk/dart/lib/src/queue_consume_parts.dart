part of 'queue_consume.dart';

final class _LeaseExtender<T> {
  _LeaseExtender({
    required this.queue,
    required this.visibilitySeconds,
    required this.fallbackVisibility,
    required this.counters,
    required this.onError,
  });

  final QueueHandle<T> queue;
  final int? visibilitySeconds;
  final int fallbackVisibility;
  final _Counters counters;
  final void Function(TerraScaleError error)? onError;
  final Map<String, _ActiveLease> _leases = <String, _ActiveLease>{};
  Timer? _timer;
  int _timerAtMs = 0;
  bool _stopped = false;

  void registerAll(List<QueueMessage<T>> messages, void Function(QueueMessage<T> message, _ActiveLease lease) add) {
    String? expiresAt;
    var nextAt = 0;
    var earliest = 1 << 62;
    for (final message in messages) {
      if (message.expiresAt != expiresAt) {
        expiresAt = message.expiresAt;
        nextAt = _computeNextExtendAtMs(message.expiresAt, fallbackVisibility);
        earliest = math.min(earliest, nextAt);
      }
      final active = _ActiveLease(id: message.id, lease: message.lease, nextExtendAtMs: nextAt);
      _leases[message.id] = active;
      add(message, active);
    }
    if (!_stopped && _leases.isNotEmpty) {
      _schedule(earliest);
    }
  }

  void _schedule(int atMs) {
    final now = DateTime.now().millisecondsSinceEpoch;
    final wakeAt = now + (atMs - now).clamp(50, 1000);
    if (_timer != null && _timerAtMs <= wakeAt) {
      return;
    }
    _timer?.cancel();
    _timerAtMs = wakeAt;
    _timer = Timer(Duration(milliseconds: wakeAt - now), _tick);
  }

  void unregister(_ActiveLease active) {
    active.done = true;
    _leases.remove(active.id);
  }

  void stop() {
    _stopped = true;
    _timer?.cancel();
    _timer = null;
    _leases.clear();
  }

  void _reschedule() {
    if (_stopped || _leases.isEmpty) {
      return;
    }
    var earliest = 1 << 62;
    for (final active in _leases.values) {
      if (active.done || active.lost || active.extending) {
        continue;
      }
      if (active.nextExtendAtMs < earliest) {
        earliest = active.nextExtendAtMs;
      }
    }
    if (earliest == 1 << 62) {
      return;
    }
    _schedule(earliest);
  }

  void _tick() {
    _timer = null;
    if (_stopped || _leases.isEmpty) {
      return;
    }
    final now = DateTime.now().millisecondsSinceEpoch;
    final due = <_ActiveLease>[];
    for (final active in _leases.values) {
      if (!active.done && !active.lost && !active.extending && active.nextExtendAtMs <= now) {
        active.extending = true;
        due.add(active);
      }
    }
    for (final active in due) {
      unawaited(_extendOne(active));
    }
    _reschedule();
  }

  Future<void> _extendOne(_ActiveLease active) async {
    try {
      final extended = await queue.extend(
        active.id,
        active.lease,
        options: visibilitySeconds == null
            ? null
            : QueueExtendOptions(visibilitySeconds: visibilitySeconds),
      );
      if (!active.done && !_stopped) {
        final next = extended.expiresAt ??
            DateTime.now().toUtc().add(Duration(seconds: fallbackVisibility)).toIso8601String();
        active.nextExtendAtMs = _computeNextExtendAtMs(next, fallbackVisibility);
      }
    } on TerraScaleError catch (error) {
      if (error.code == queueCodeLeaseLost) {
        if (!active.lost) {
          active.lost = true;
          counters.leaseLost++;
        }
        _leases.remove(active.id);
      } else if (!active.done && !_stopped) {
        onError?.call(error);
        active.nextExtendAtMs = DateTime.now().millisecondsSinceEpoch + _extendRetryMs;
      }
    } finally {
      active.extending = false;
      if (!_stopped) {
        _reschedule();
      }
    }
  }
}

final class _AckBatcher<T> {
  _AckBatcher({
    required this.queue,
    required this.counters,
    required this.onError,
  });

  final QueueHandle<T> queue;
  final _Counters counters;
  final void Function(TerraScaleError error)? onError;
  final Queue<QueueLeaseRef> _pending = Queue<QueueLeaseRef>();
  int _inFlight = 0;
  bool _closing = false;
  Completer<void>? _idleCompleter;

  void enqueue(QueueLeaseRef ref) {
    _pending.addLast(ref);
    _pump();
  }

  Future<void> flushAndClose() async {
    _closing = true;
    _pump();
    while (_inFlight > 0 || _pending.isNotEmpty) {
      final completer = _idleCompleter ??= Completer<void>();
      await completer.future;
    }
  }

  void _pump() {
    while (_pending.isNotEmpty &&
        (_inFlight == 0 ||
            (_inFlight < _ackMaxInFlight && (_closing || _pending.length >= _ackBatchThreshold)))) {
      final count = math.min(_pending.length, maxQueueBatch);
      final batch = List<QueueLeaseRef>.generate(count, (_) => _pending.removeFirst(), growable: false);
      _inFlight++;
      unawaited(_sendBatch(batch));
    }
  }

  Future<void> _sendBatch(List<QueueLeaseRef> batch) async {
    try {
      final result = await queue.ackBatch(batch);
      counters.acknowledged += result.acknowledged;
      counters.leaseLost += result.lost.length;
    } on TerraScaleError catch (error) {
      if (error.code == queueCodeLeaseLost) {
        counters.leaseLost += batch.length;
      } else {
        onError?.call(error);
      }
    } finally {
      _inFlight--;
      _pump();
      if (_inFlight == 0 && _pending.isEmpty) {
        final idle = _idleCompleter;
        _idleCompleter = null;
        idle?.complete();
      }
    }
  }
}
