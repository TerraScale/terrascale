import 'dart:async';
import 'dart:collection';
import 'dart:math' as math;

import 'errors.dart';
import 'queue.dart';

part 'queue_consume_parts.dart';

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
const Duration _stopGrace = Duration(seconds: 2);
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
  final parts = <List<QueueMessage<T>>>[
    for (var from = 0; from < messages.length; from += maxQueueBatch)
      messages.sublist(from, math.min(from + maxQueueBatch, messages.length)),
  ];
  await _inParallel(parts, 4, (part) async {
    try {
      await queue.release(<QueueLeaseRef>[for (final message in part) message.ref]);
    } on TerraScaleError catch (error) {
      if (error.status == 404 || error.status == 405) {
        await _inParallel(part, 16, (message) async {
          try {
            await queue.retry(message.id, message.lease, options: const QueueRetryOptions(delayMs: 0));
          } on TerraScaleError catch (_) {}
        });
      }
    }
  });
}

Future<void> _inParallel<E>(List<E> items, int width, Future<void> Function(E item) run) async {
  var next = 0;
  await Future.wait<void>(
    List<Future<void>>.generate(math.min(width, items.length), (_) async {
      while (next < items.length) {
        await run(items[next++]);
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
  var running = 0;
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
    final held = requested + readyBuffer.length + running;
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

  final clock = Stopwatch()..start();
  late final Future<void> Function(QueueMessage<T> message, _ActiveLease? activeLease) handleOne;
  var dispatching = false;

  void dispatchReady() {
    if (dispatching) {
      return;
    }
    dispatching = true;
    while (!cancelled && running < concurrency && readyBuffer.isNotEmpty) {
      final item = readyBuffer.removeFirst();
      final message = item.message;
      final activeLease = item.lease;
      if (activeLease != null && activeLease.lost) {
        leaseExtender?.unregister(activeLease);
        continue;
      }
      running++;
      unawaited(handleOne(message, activeLease));
    }
    dispatching = false;
  }

  handleOne = (QueueMessage<T> message, _ActiveLease? activeLease) async {
    try {
      final started = clock.elapsedMicroseconds;
      QueueDecision? decision;
      Object? thrown;
      try {
        decision = await handler(message);
      } catch (cause) {
        thrown = cause;
      } finally {
        observeHandler(clock.elapsedMicroseconds - started);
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
    } finally {
      running--;
      dispatchReady();
      wakeReceivers();
      if (running == 0 && stopFetching && (cancelled || readyBuffer.isEmpty)) {
        final done = drainComplete;
        if (done != null && !done.isCompleted) {
          drainComplete = null;
          done.complete();
        }
      }
    }
  };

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
              if (extra || backlog) {
                pendingReleases.add(lateRelease.timeout(_stopGrace, onTimeout: () {}));
              }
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
        if (leaseExtender == null) {
          for (final msg in messages) {
            readyBuffer.addLast(_QueuedItem<T>(msg, null));
          }
        } else {
          leaseExtender.registerAll(messages, (msg, active) => readyBuffer.addLast(_QueuedItem<T>(msg, active)));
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
  if (!cancelled && (readyBuffer.isNotEmpty || running > 0)) {
    dispatchReady();
    while (!cancelled && (readyBuffer.isNotEmpty || running > 0)) {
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
  while (running > 0) {
    final done = drainComplete ??= Completer<void>();
    await done.future;
  }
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
