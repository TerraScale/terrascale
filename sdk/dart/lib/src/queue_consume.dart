import 'dart:async';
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

const int _minBackoffMs = 250;
const int _maxBackoffMs = 30000;
const int _maxRetryDelayMs = 300000;
const int _extendRetryMs = 2000;
const int _minExtendDelayMs = 500;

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

int _computeExtendDelayMs(String expiresAt, int fallbackVisibilitySeconds) {
  final parsed = DateTime.tryParse(expiresAt);
  final remaining = parsed == null
      ? fallbackVisibilitySeconds * 1000
      : parsed.toUtc().difference(DateTime.now().toUtc()).inMilliseconds;
  return math.max(_minExtendDelayMs, remaining ~/ 2);
}

final class _Counters {
  int received = 0;
  int acknowledged = 0;
  int retried = 0;
  int failed = 0;
  int leaseLost = 0;
}

final class _AckBatcher<T> {
  _AckBatcher({
    required this.queue,
    required this.concurrency,
    required this.counters,
    required this.onError,
  });

  final QueueHandle<T> queue;
  final int concurrency;
  final _Counters counters;
  final void Function(TerraScaleError error)? onError;
  final List<QueueLeaseRef> _pending = <QueueLeaseRef>[];
  Completer<void>? _flushLoop;
  bool _closed = false;

  void enqueue(QueueLeaseRef ref, {required bool hasOtherInFlight}) {
    _pending.add(ref);
    if (_flushLoop == null) {
      _flushLoop = Completer<void>();
      unawaited(_run(yieldOnce: concurrency > 1 && !_closed && hasOtherInFlight && _pending.length < maxQueueBatch));
    }
  }

  Future<void> flushAndClose() async {
    _closed = true;
    final active = _flushLoop;
    if (active != null) {
      await active.future;
    }
    if (_pending.isNotEmpty) {
      await _drain();
    }
  }

  Future<void> _run({required bool yieldOnce}) async {
    try {
      if (yieldOnce) {
        await Future<void>.value();
      }
      await _drain();
    } finally {
      final done = _flushLoop;
      _flushLoop = null;
      done?.complete();
    }
  }

  Future<void> _drain() async {
    while (_pending.isNotEmpty) {
      final count = math.min(_pending.length, maxQueueBatch);
      final batch = _pending.sublist(0, count);
      _pending.removeRange(0, count);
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

Future<List<QueueMessage<T>>?> _receiveCancellable<T>(
  QueueHandle<T> queue,
  QueueReceiveOptions receiveOptions,
  QueueCancelToken? cancelToken,
) async {
  if (cancelToken == null) {
    return queue.receive(options: receiveOptions);
  }
  if (cancelToken.isCancelled) {
    return null;
  }
  final receiveFuture = queue.receive(options: receiveOptions);
  var wonCancel = false;
  final winner = await Future.any<Object?>(<Future<Object?>>[
    receiveFuture.then<Object?>((messages) => messages),
    cancelToken.onCancel.then<Object?>((_) {
      wonCancel = true;
      return null;
    }),
  ]);
  if (wonCancel || cancelToken.isCancelled) {
    if (winner is List<QueueMessage<T>> && winner.isNotEmpty) {
      unawaited(_releaseMessages(queue, winner));
    } else if (wonCancel) {
      unawaited(
        receiveFuture.then<void>(
          (messages) {
            if (messages.isNotEmpty) {
              unawaited(_releaseMessages(queue, messages));
            }
          },
          onError: (_) {},
        ),
      );
    }
    return null;
  }
  return winner as List<QueueMessage<T>>?;
}

Future<void> _releaseMessages<T>(QueueHandle<T> queue, List<QueueMessage<T>> messages) async {
  for (final msg in messages) {
    try {
      await queue.retry(msg.id, msg.lease, options: const QueueRetryOptions(delayMs: 0));
    } catch (_) {}
  }
}

Future<QueueConsumeSummary> consumeQueue<T>(
  QueueHandle<T> queue,
  QueueHandler<T> handler,
  QueueConsumeOptions options,
) async {
  requireQueueIntInRange('concurrency', options.concurrency, 1, maxQueueReceive);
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
  final counters = _Counters();
  final running = <Future<void>>{};
  final ackBatcher = _AckBatcher<T>(
    queue: queue,
    concurrency: concurrency,
    counters: counters,
    onError: options.onError,
  );

  var backoffMs = _minBackoffMs;
  TerraScaleError? fatalError;

  Future<void> processMessage(QueueMessage<T> message) async {
    var stoppedExtend = false;
    var leaseLost = false;
    Timer? extendTimer;

    void scheduleExtend(String expiresAt) {
      if (!options.autoExtend || stoppedExtend) {
        return;
      }
      final delayMs = _computeExtendDelayMs(expiresAt, fallbackVisibility);
      extendTimer = Timer(Duration(milliseconds: delayMs), () {
        unawaited(() async {
          if (stoppedExtend) {
            return;
          }
          try {
            final extended = await queue.extend(
              message.id,
              message.lease,
              options: options.visibilitySeconds == null
                  ? null
                  : QueueExtendOptions(visibilitySeconds: options.visibilitySeconds),
            );
            if (stoppedExtend) {
              return;
            }
            scheduleExtend(
              extended.expiresAt ??
                  DateTime.now().toUtc().add(Duration(milliseconds: delayMs * 2)).toIso8601String(),
            );
          } on TerraScaleError catch (error) {
            if (stoppedExtend) {
              return;
            }
            if (error.code == queueCodeLeaseLost) {
              leaseLost = true;
              stoppedExtend = true;
              counters.leaseLost++;
            } else {
              options.onError?.call(error);
              scheduleExtend(
                DateTime.now().toUtc().add(const Duration(milliseconds: _extendRetryMs)).toIso8601String(),
              );
            }
          }
        }());
      });
    }

    scheduleExtend(message.expiresAt);
    QueueDecision? decision;
    Object? thrown;
    try {
      decision = await handler(message);
    } catch (cause) {
      thrown = cause;
    } finally {
      stoppedExtend = true;
      extendTimer?.cancel();
    }

    if (leaseLost) {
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
          counters.leaseLost++;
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
          counters.leaseLost++;
        } else {
          options.onError?.call(error);
        }
      }
      return;
    }

    ackBatcher.enqueue(message.ref, hasOtherInFlight: running.length > 1);
  }

  while ((cancelToken == null || !cancelToken.isCancelled) &&
      (maxMessages == null || counters.received < maxMessages)) {
    if (running.length >= concurrency) {
      await Future.any<void>(running);
      continue;
    }
    final remaining = maxMessages == null ? concurrency : maxMessages - counters.received;
    final room = math.min(concurrency - running.length, remaining);
    final List<QueueMessage<T>>? messages;
    try {
      messages = await _receiveCancellable<T>(
        queue,
        QueueReceiveOptions(
          limit: room,
          waitMs: waitMs,
          visibilitySeconds: options.visibilitySeconds,
        ),
        cancelToken,
      );
    } on TerraScaleError catch (error) {
      if (error.kind == TerraScaleErrorKind.aborted || cancelToken?.isCancelled == true) {
        break;
      }
      if (!error.isRetryable) {
        fatalError = error;
        break;
      }
      options.onError?.call(error);
      final wait = math.max(backoffMs, (error.retryAfterSeconds ?? 0) * 1000);
      backoffMs = math.min(_maxBackoffMs, backoffMs * 2);
      if (!await _sleepCancellable(wait, cancelToken)) {
        break;
      }
      continue;
    }
    if (messages == null) {
      break;
    }
    backoffMs = _minBackoffMs;
    for (final message in messages) {
      counters.received++;
      late final Future<void> task;
      task = processMessage(message).whenComplete(() {
        running.remove(task);
      });
      running.add(task);
    }
  }

  await Future.wait<void>(running.toList(growable: false));
  await ackBatcher.flushAndClose();

  if (fatalError != null) {
    throw fatalError;
  }

  return QueueConsumeSummary(
    received: counters.received,
    acknowledged: counters.acknowledged,
    retried: counters.retried,
    failed: counters.failed,
    leaseLost: counters.leaseLost,
  );
}
