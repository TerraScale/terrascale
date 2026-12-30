import 'dart:async';
import 'dart:collection';
import 'dart:math' as math;

import 'errors.dart';
import 'queue.dart';

sealed class QueueDecision {
  const QueueDecision();

  static const QueueDecision ack = QueueAckDecision();

  static QueueDecision retry({int delayMs = 0}) => QueueRetryDecision(delayMs: delayMs);
}

final class QueueAckDecision extends QueueDecision {
  const QueueAckDecision();
}

final class QueueRetryDecision extends QueueDecision {
  const QueueRetryDecision({this.delayMs = 0});

  final int delayMs;
}

typedef QueueHandler<T> = FutureOr<QueueDecision?> Function(QueueMessage<T> message);

final class QueueCancelToken {
  bool _cancelled = false;
  final Completer<void> _completer = Completer<void>();

  bool get isCancelled => _cancelled;

  Future<void> get onCancel => _completer.future;

  void cancel() {
    if (_cancelled) {
      return;
    }
    _cancelled = true;
    _completer.complete();
  }
}

final class QueueConsumeOptions {
  const QueueConsumeOptions({
    this.cancelToken,
    this.concurrency = 1,
    this.waitMs = defaultQueueWaitMs,
    this.visibilitySeconds,
    this.autoExtend = true,
    this.maxMessages,
    this.fixedRetryDelayMs,
    this.retryDelayMs,
    this.onError,
    this.onHandlerError,
  });

  final QueueCancelToken? cancelToken;
  final int concurrency;
  final int waitMs;
  final int? visibilitySeconds;
  final bool autoExtend;
  final int? maxMessages;
  final int? fixedRetryDelayMs;
  final int Function(int attempt, Object cause)? retryDelayMs;
  final void Function(TerraScaleError error)? onError;
  final void Function(Object cause, String messageId)? onHandlerError;
}

final class QueueConsumeSummary {
  const QueueConsumeSummary({
    required this.received,
    required this.acknowledged,
    required this.retried,
    required this.failed,
    required this.leaseLost,
  });

  final int received;
  final int acknowledged;
  final int retried;
  final int failed;
  final int leaseLost;
}

const int _minBackoffMs = 100;
const int _maxBackoffMs = 5000;
const int _maxRetryDelayMs = 300000;
const int _extendRetryMs = 1000;
const int _minExtendDelayMs = 500;
const int _ackMaxInFlight = 10;
const int _ackBatchThreshold = 100;
const int _maxReceivers = 12;
const int _maxAhead = 4000;
const int _aheadTimeMicros = 500000;

bool _isTransientReceiveError(TerraScaleError error) {
  if (error.isRetryable) {
    return true;
  }
  if (nonRetryableErrorCodes.contains(error.code)) {
    return false;
  }
  return error.kind == TerraScaleErrorKind.network ||
      error.kind == TerraScaleErrorKind.timeout ||
      (error.kind == TerraScaleErrorKind.http &&
          (error.status == 429 ||
              error.status == 502 ||
              error.status == 503 ||
              error.status == 504));
}

int _defaultRetryDelayMs(int attempt) {
  final shift = (attempt - 1).clamp(0, 16);
  return math.min(_maxRetryDelayMs, 1000 << shift);
}

int _retryDelayFor(QueueConsumeOptions options, int attempt, Object cause) {
  final configured = options.fixedRetryDelayMs ?? options.retryDelayMs?.call(attempt, cause);
  final value = configured ?? _defaultRetryDelayMs(attempt);
  return value > 0 ? value : 0;
}

String _truncateError(Object cause) {
  final raw = cause.toString();
  final text = raw.isEmpty ? 'handler_error' : raw;
  return text.length > maxQueueErrorLength ? text.substring(0, maxQueueErrorLength) : text;
}

int _computeNextExtendAtMs(String expiresAt, int fallbackVisibilitySeconds) {
  final now = DateTime.now().millisecondsSinceEpoch;
  final parsed = DateTime.tryParse(expiresAt);
  final remaining = parsed == null
      ? fallbackVisibilitySeconds * 1000
      : parsed.toUtc().millisecondsSinceEpoch - now;
  return now + math.max(_minExtendDelayMs, remaining ~/ 2);
}

final class _Counters {
  int received = 0;
  int acknowledged = 0;
  int retried = 0;
  int failed = 0;
  int leaseLost = 0;
}

final class _ActiveLease {
  _ActiveLease({
    required this.id,
    required this.lease,
    required this.nextExtendAtMs,
  });

  final String id;
  final String lease;
  int nextExtendAtMs;
  bool extending = false;
  bool done = false;
  bool lost = false;
}

final class _QueuedItem<T> {
  const _QueuedItem(this.message, this.lease);

  final QueueMessage<T> message;
  final _ActiveLease? lease;
}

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
  bool _stopped = false;

  _ActiveLease register(String id, String lease, String expiresAt) {
    final nextAt = _computeNextExtendAtMs(expiresAt, fallbackVisibility);
    final active = _ActiveLease(id: id, lease: lease, nextExtendAtMs: nextAt);
    _leases[id] = active;
    _reschedule();
    return active;
  }

  void unregister(_ActiveLease active) {
    active.done = true;
    _leases.remove(active.id);
    if (_leases.isEmpty) {
      _timer?.cancel();
      _timer = null;
    }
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
    final now = DateTime.now().millisecondsSinceEpoch;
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
    final delayMs = (earliest - now).clamp(50, 1000);
    _timer?.cancel();
    _timer = Timer(Duration(milliseconds: delayMs), _tick);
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

Future<bool> _sleepCancellable(int delayMs, QueueCancelToken? cancelToken) async {
  if (cancelToken == null) {
    await Future<void>.delayed(Duration(milliseconds: delayMs));
    return true;
  }
  if (cancelToken.isCancelled) {
    return false;
  }
  final done = Completer<bool>();
  final subTimer = Timer(Duration(milliseconds: delayMs), () {
    if (!done.isCompleted) {
      done.complete(true);
    }
  });
  unawaited(
    cancelToken.onCancel.then((_) {
      subTimer.cancel();
      if (!done.isCompleted) {
        done.complete(false);
      }
    }),
  );
  return done.future;
}

Future<void> _releaseMessages<T>(QueueHandle<T> queue, List<QueueMessage<T>> messages) async {
  if (messages.isEmpty) {
    return;
  }
  var next = 0;
  final workers = math.min(4, messages.length);
  await Future.wait<void>(
    List<Future<void>>.generate(workers, (_) async {
      while (true) {
        final i = next++;
        if (i >= messages.length) {
          return;
        }
        final msg = messages[i];
        try {
          await queue.retry(msg.id, msg.lease, options: const QueueRetryOptions(delayMs: 0));
        } catch (_) {}
      }
    }),
  );
}

Future<QueueConsumeSummary> consumeQueue<T>(
  QueueHandle<T> queue,
  QueueHandler<T> handler,
  QueueConsumeOptions options,
) async {
  if (options.concurrency < 1) {
    throw queueInvalid('concurrency must be at least 1.');
  }
  requireQueueIntInRange('waitMs', options.waitMs, 0, maxQueueWaitMs);
  requireQueueIntInRange(
    'visibilitySeconds',
    options.visibilitySeconds,
    1,
    maxQueueVisibilitySeconds,
  );
  final maxMessages = options.maxMessages;
  if (maxMessages != null && maxMessages < 1) {
    throw queueInvalid('maxMessages must be at least 1.');
  }

  final concurrency = options.concurrency;
  final waitMs = options.waitMs;
  final cancelToken = options.cancelToken;
  final fallbackVisibility = options.visibilitySeconds ?? defaultQueueVisibilitySeconds;
  final int base = concurrency + math.min<int>(concurrency, maxQueueReceive);
  final int ceiling = math.max<int>(base, _maxAhead);

  final counters = _Counters();
  final running = <Future<void>>{};
  final readyBuffer = Queue<_QueuedItem<T>>();
  final ackBatcher = _AckBatcher<T>(
    queue: queue,
    counters: counters,
    onError: options.onError,
  );
  final leaseExtender = options.autoExtend
      ? _LeaseExtender<T>(
          queue: queue,
          visibilitySeconds: options.visibilitySeconds,
          fallbackVisibility: fallbackVisibility,
          counters: counters,
          onError: options.onError,
        )
      : null;

  var requested = 0;
  var stopFetching = false;
  var cancelled = false;
  var backlog = false;
  var handlerMicros = 0;
  TerraScaleError? fatalError;
  Completer<void>? mainWake;
  final extraWake = Queue<Completer<void>>();
  final pendingReleases = <Future<void>>[];
  Completer<void>? drainComplete;

  void wakeMain() {
    final w = mainWake;
    if (w != null && !w.isCompleted) {
      mainWake = null;
      w.complete();
    }
  }

  void wakeAll() {
    wakeMain();
    while (extraWake.isNotEmpty) {
      final w = extraWake.removeFirst();
      if (!w.isCompleted) {
        w.complete();
      }
    }
  }

  void wakeReceivers() {
    wakeMain();
    if (backlog && extraWake.isNotEmpty) {
      final w = extraWake.removeFirst();
      if (!w.isCompleted) {
        w.complete();
      }
    }
  }

  int capacity() {
    if (handlerMicros <= 0 || ceiling == base) {
      return base;
    }
    final ahead = (concurrency * _aheadTimeMicros) ~/ handlerMicros;
    if (ahead < base) {
      return base;
    }
    return ahead > ceiling ? ceiling : ahead;
  }

  void observeHandler(int spentMicros) {
    final sample = spentMicros < 1 ? 1 : spentMicros;
    if (handlerMicros <= 0) {
      handlerMicros = sample;
    } else if (sample < handlerMicros) {
      final next = handlerMicros - ((handlerMicros - sample) ~/ 8);
      handlerMicros = next < 1 ? 1 : next;
    } else {
      handlerMicros = handlerMicros + ((sample - handlerMicros + 1) ~/ 2);
    }
  }

  int reserveSlots() {
    final held = requested + readyBuffer.length + running.length;
    final cap = capacity();
    var take = math.min(maxQueueReceive, cap - held);
    if (maxMessages != null) {
      final remaining = maxMessages - (counters.received + requested);
      if (remaining < take) {
        take = remaining;
      }
    }
    if (take <= 0) {
      return 0;
    }
    if (held > 0 && maxMessages == null && take < math.min(maxQueueReceive, (cap + 1) ~/ 2)) {
      return 0;
    }
    if (held > 0 && maxMessages != null) {
      final remaining = maxMessages - (counters.received + requested);
      if (remaining >= math.min(maxQueueReceive, (cap + 1) ~/ 2) &&
          take < math.min(maxQueueReceive, (cap + 1) ~/ 2)) {
        return 0;
      }
    }
    requested += take;
    return take;
  }

  void dispatchReady() {
    while (!cancelled && running.length < concurrency && readyBuffer.isNotEmpty) {
      final item = readyBuffer.removeFirst();
      final message = item.message;
      final activeLease = item.lease;
      if (activeLease != null && activeLease.lost) {
        leaseExtender?.unregister(activeLease);
        continue;
      }
      late final Future<void> task;
      task = () async {
        final sw = Stopwatch()..start();
        QueueDecision? decision;
        Object? thrown;
        try {
          decision = await handler(message);
        } catch (cause) {
          thrown = cause;
        } finally {
          sw.stop();
          observeHandler(sw.elapsedMicroseconds);
          if (activeLease != null) {
            leaseExtender?.unregister(activeLease);
          }
        }

        if (activeLease != null && activeLease.lost) {
          return;
        }

        if (thrown != null) {
          counters.failed++;
          options.onHandlerError?.call(thrown, message.id);
          final retryDelay = _retryDelayFor(options, message.attempt, thrown);
          try {
            await queue.retry(
              message.id,
              message.lease,
              options: QueueRetryOptions(
                delayMs: retryDelay > 0 ? retryDelay : null,
                error: _truncateError(thrown),
              ),
            );
            counters.retried++;
          } on TerraScaleError catch (error) {
            if (error.code == queueCodeLeaseLost) {
              if (activeLease == null || !activeLease.lost) {
                if (activeLease != null) {
                  activeLease.lost = true;
                }
                counters.leaseLost++;
              }
            } else {
              options.onError?.call(error);
            }
          }
          return;
        }

        if (decision is QueueRetryDecision) {
          try {
            await queue.retry(
              message.id,
              message.lease,
              options: QueueRetryOptions(
                delayMs: decision.delayMs > 0 ? decision.delayMs : null,
              ),
            );
            counters.retried++;
          } on TerraScaleError catch (error) {
            if (error.code == queueCodeLeaseLost) {
              if (activeLease == null || !activeLease.lost) {
                if (activeLease != null) {
                  activeLease.lost = true;
                }
                counters.leaseLost++;
              }
            } else {
              options.onError?.call(error);
            }
          }
          return;
        }

        ackBatcher.enqueue(message.ref);
      }()
          .whenComplete(() {
        running.remove(task);
        dispatchReady();
        wakeReceivers();
        if (stopFetching && readyBuffer.isEmpty && running.isEmpty) {
          final done = drainComplete;
          if (done != null && !done.isCompleted) {
            drainComplete = null;
            done.complete();
          }
        }
      });
      running.add(task);
    }
  }

  final cancelDone = Completer<void>();
  if (cancelToken != null) {
    unawaited(
      cancelToken.onCancel.then((_) {
        stopFetching = true;
        cancelled = true;
        if (!cancelDone.isCompleted) {
          cancelDone.complete();
        }
        wakeAll();
      }),
    );
  }

  Future<void> receiverLoop({required bool extra}) async {
    var failures = 0;
    final recvWait = extra ? 0 : waitMs;
    while (!stopFetching && (cancelToken == null || !cancelToken.isCancelled)) {
      if (maxMessages != null && counters.received >= maxMessages) {
        stopFetching = true;
        wakeAll();
        return;
      }
      final reqLimit = (!extra || backlog) ? reserveSlots() : 0;
      if (reqLimit <= 0) {
        if (extra) {
          final w = Completer<void>();
          extraWake.addLast(w);
          await w.future;
        } else {
          final w = mainWake ??= Completer<void>();
          await w.future;
        }
        continue;
      }
      List<QueueMessage<T>> messages;
      try {
        final future = queue.receive(
          options: QueueReceiveOptions(
            limit: reqLimit,
            waitMs: recvWait,
            visibilitySeconds: options.visibilitySeconds,
          ),
        );
        if (cancelToken != null) {
          final won = await Future.any<Object?>(<Future<Object?>>[
            future.then<Object?>((m) => m),
            cancelDone.future.then<Object?>((_) => null),
          ]);
          if (won == null || cancelled || cancelToken.isCancelled) {
            requested -= reqLimit;
            if (won is List<QueueMessage<T>> && won.isNotEmpty) {
              pendingReleases.add(_releaseMessages(queue, won));
            } else if (won == null) {
              final lateRelease = future.then<void>(
                (lateMessages) async {
                  if (lateMessages.isNotEmpty) {
                    await _releaseMessages(queue, lateMessages);
                  }
                },
                onError: (_) {},
              );
              pendingReleases.add(lateRelease);
            }
            wakeAll();
            return;
          }
          messages = won as List<QueueMessage<T>>;
        } else {
          messages = await future;
        }
      } on TerraScaleError catch (error) {
        requested -= reqLimit;
        if (error.kind == TerraScaleErrorKind.aborted || cancelToken?.isCancelled == true) {
          wakeAll();
          return;
        }
        if (!_isTransientReceiveError(error)) {
          fatalError ??= error;
          stopFetching = true;
          cancelled = true;
          wakeAll();
          return;
        }
        options.onError?.call(error);
        failures++;
        final backoff = math.min(_maxBackoffMs, _minBackoffMs << math.min(failures, 6));
        final wait = math.max(backoff, (error.retryAfterSeconds ?? 0) * 1000);
        if (!await _sleepCancellable(wait, cancelToken)) {
          wakeAll();
          return;
        }
        continue;
      }
      requested -= reqLimit;
      failures = 0;
      backlog = messages.length == reqLimit;
      if (cancelled || cancelToken?.isCancelled == true) {
        if (messages.isNotEmpty) {
          pendingReleases.add(_releaseMessages(queue, messages));
        }
        wakeAll();
        return;
      }
      if (messages.isNotEmpty) {
        counters.received += messages.length;
        for (final msg in messages) {
          final active = leaseExtender?.register(msg.id, msg.lease, msg.expiresAt);
          readyBuffer.addLast(_QueuedItem<T>(msg, active));
        }
        dispatchReady();
        if (maxMessages != null && counters.received >= maxMessages) {
          stopFetching = true;
          wakeAll();
          return;
        }
      }
      wakeReceivers();
    }
  }

  await Future.wait<void>(
    List<Future<void>>.generate(_maxReceivers, (i) => receiverLoop(extra: i > 0)),
  );
  stopFetching = true;
  if (!cancelled && (readyBuffer.isNotEmpty || running.isNotEmpty)) {
    dispatchReady();
    while (!cancelled && (readyBuffer.isNotEmpty || running.isNotEmpty)) {
      final done = drainComplete ??= Completer<void>();
      await done.future;
    }
  }
  if (readyBuffer.isNotEmpty) {
    final leftover = <QueueMessage<T>>[];
    while (readyBuffer.isNotEmpty) {
      final item = readyBuffer.removeFirst();
      if (item.lease != null) {
        leaseExtender?.unregister(item.lease!);
      }
      leftover.add(item.message);
    }
    pendingReleases.add(_releaseMessages(queue, leftover));
  }
  await Future.wait<void>(running.toList(growable: false));
  leaseExtender?.stop();
  await ackBatcher.flushAndClose();
  if (pendingReleases.isNotEmpty) {
    await Future.wait<void>(pendingReleases);
  }

  if (fatalError != null) {
    throw fatalError!;
  }

  return QueueConsumeSummary(
    received: counters.received,
    acknowledged: counters.acknowledged,
    retried: counters.retried,
    failed: counters.failed,
    leaseLost: counters.leaseLost,
  );
}
