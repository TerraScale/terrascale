import 'dart:async';
import 'dart:convert';
import 'dart:math' as math;
import 'dart:typed_data';

import 'errors.dart';
import 'queue_models.dart';
import 'transport.dart';

const int defaultQueueBatchInFlight = 16;
const int maxAutoBatchBytes = 1900000;
final Uint8List _batchPrefix = utf8.encode('{"messages":[');
final Uint8List _batchSuffix = utf8.encode(']}');

final class BatchCredential {
  const BatchCredential({
    required this.revision,
    required this.token,
    required this.fromProvider,
  });

  final int revision;
  final String? token;
  final bool fromProvider;
}

final class _LaneKey {
  const _LaneKey({
    required this.queuePath,
    required this.isAck,
    required this.idempotent,
    required this.revision,
    required this.token,
    required this.fromProvider,
  });

  final String queuePath;
  final bool isAck;
  final bool idempotent;
  final int revision;
  final String? token;
  final bool fromProvider;

  @override
  bool operator ==(Object other) {
    return other is _LaneKey &&
        other.queuePath == queuePath &&
        other.isAck == isAck &&
        other.idempotent == idempotent &&
        other.revision == revision &&
        other.token == token &&
        other.fromProvider == fromProvider;
  }

  @override
  int get hashCode => Object.hash(queuePath, isAck, idempotent, revision, token, fromProvider);
}

TerraScaleError _clientClosedError() => TerraScaleError(
      kind: TerraScaleErrorKind.aborted,
      code: 'aborted',
      message: 'Client was closed.',
    );

TerraScaleError _leaseLostError() => TerraScaleError(
      kind: TerraScaleErrorKind.http,
      code: queueCodeLeaseLost,
      message: 'The message lease is no longer active.',
      status: 409,
      retryable: false,
      outcomeUnknown: false,
    );

abstract class _PendingItem {
  _PendingItem(this.payloadBytes);

  final Uint8List payloadBytes;
  bool cancelled = false;

  String? get ackId => null;
  void fail(TerraScaleError error);
}

final class _PendingSend extends _PendingItem {
  _PendingSend(super.payloadBytes, this.completer);

  final Completer<QueueSent> completer;

  @override
  void fail(TerraScaleError error) {
    if (!completer.isCompleted) {
      completer.completeError(error);
    }
  }
}

final class _PendingAck extends _PendingItem {
  _PendingAck(this.id, this.lease, super.payloadBytes, this.completer);

  final String id;
  final String lease;
  final Completer<QueueMutation> completer;

  @override
  String get ackId => id;

  @override
  void fail(TerraScaleError error) {
    if (!completer.isCompleted) {
      completer.completeError(error);
    }
  }
}

final class _BatchLane {
  _BatchLane(this.key, this.transport, this.sendUri, this.batchUri, this.ackUri, this.ackBatchUri);

  final _LaneKey key;
  final TerraScaleTransport transport;
  final Uri sendUri;
  final Uri batchUri;
  final Uri ackUri;
  final Uri ackBatchUri;
  final List<_PendingItem> pending = <_PendingItem>[];
  int pendingStart = 0;
  int inFlight = 0;

  int get pendingCount => pending.length - pendingStart;

  _PendingItem get firstPending => pending[pendingStart];

  _PendingItem removeFirstPending() {
    final item = pending[pendingStart++];
    if (pendingStart == pending.length) {
      pending.clear();
      pendingStart = 0;
    } else if (pendingStart > 64 && pendingStart * 2 >= pending.length) {
      pending.removeRange(0, pendingStart);
      pendingStart = 0;
    }
    return item;
  }

  void clearPending(List<_PendingItem> out) {
    for (var i = pendingStart; i < pending.length; i++) {
      out.add(pending[i]);
    }
    pending.clear();
    pendingStart = 0;
  }
}

final class QueueAutoBatcherRegistry {
  QueueAutoBatcherRegistry({this.maxInFlight = defaultQueueBatchInFlight});

  final int maxInFlight;
  final Map<_LaneKey, _BatchLane> _lanes = <_LaneKey, _BatchLane>{};
  bool _closed = false;

  Future<QueueSent> enqueueSend({
    required TerraScaleTransport transport,
    required String queuePath,
    required Uri sendUri,
    required Uri batchUri,
    required Uint8List payloadBytes,
    required bool idempotent,
    required BatchCredential credential,
    Future<void>? cancelSignal,
  }) async {
    if (_closed) {
      throw _clientClosedError();
    }
    final key = _LaneKey(
      queuePath: queuePath,
      isAck: false,
      idempotent: idempotent,
      revision: credential.revision,
      token: credential.token,
      fromProvider: credential.fromProvider,
    );
    final existing = _lanes[key];
    if (existing == null || (existing.inFlight < maxInFlight && existing.pendingCount == 0)) {
      final lane = existing ?? _createLane(key, transport, sendUri, batchUri, sendUri, batchUri);
      lane.inFlight++;
      try {
        final json = await transport.requestJsonObjectBytes(
          method: 'POST',
          path: '$queuePath/send',
          prebuiltUri: sendUri,
          bodyBytes: payloadBytes,
          idempotent: idempotent,
          expectedRevision: key.revision,
        );
        return QueueSent.fromJson(json);
      } finally {
        _onBatchFinished(lane);
      }
    }
    final completer = Completer<QueueSent>();
    final item = _PendingSend(payloadBytes, completer);
    existing.pending.add(item);
    if (cancelSignal != null) {
      unawaited(
        cancelSignal.then((_) {
          item.cancelled = true;
          if (!completer.isCompleted) {
            completer.completeError(
              TerraScaleError(
                kind: TerraScaleErrorKind.aborted,
                code: 'aborted',
                message: 'Request was cancelled.',
              ),
            );
          }
        }),
      );
    }
    if (existing.inFlight < maxInFlight) {
      final batch = _popBatch(existing);
      if (batch != null) {
        existing.inFlight++;
        unawaited(_dispatch(existing, batch));
      }
    }
    return completer.future;
  }

  Future<QueueMutation> enqueueAck({
    required TerraScaleTransport transport,
    required String queuePath,
    required Uri ackUri,
    required Uri ackBatchUri,
    required String id,
    required String lease,
    required Uint8List payloadBytes,
    required BatchCredential credential,
    Future<void>? cancelSignal,
  }) async {
    if (_closed) {
      throw _clientClosedError();
    }
    final key = _LaneKey(
      queuePath: queuePath,
      isAck: true,
      idempotent: false,
      revision: credential.revision,
      token: credential.token,
      fromProvider: credential.fromProvider,
    );
    final existing = _lanes[key];
    if (existing == null || (existing.inFlight < maxInFlight && existing.pendingCount == 0)) {
      final lane = existing ?? _createLane(key, transport, ackUri, ackBatchUri, ackUri, ackBatchUri);
      lane.inFlight++;
      try {
        final json = await transport.requestJsonObjectBytes(
          method: 'POST',
          path: '$queuePath/ack',
          prebuiltUri: ackUri,
          bodyBytes: payloadBytes,
          idempotent: false,
          expectedRevision: key.revision,
        );
        return QueueMutation.fromJson(json);
      } finally {
        _onBatchFinished(lane);
      }
    }
    final completer = Completer<QueueMutation>();
    final item = _PendingAck(id, lease, payloadBytes, completer);
    existing.pending.add(item);
    if (cancelSignal != null) {
      unawaited(
        cancelSignal.then((_) {
          item.cancelled = true;
          if (!completer.isCompleted) {
            completer.completeError(
              TerraScaleError(
                kind: TerraScaleErrorKind.aborted,
                code: 'aborted',
                message: 'Request was cancelled.',
              ),
            );
          }
        }),
      );
    }
    if (existing.inFlight < maxInFlight) {
      final batch = _popBatch(existing);
      if (batch != null) {
        existing.inFlight++;
        unawaited(_dispatch(existing, batch));
      }
    }
    return completer.future;
  }

  void close() {
    if (_closed) {
      return;
    }
    _closed = true;
    final drained = <_PendingItem>[];
    final toRemove = <_LaneKey>[];
    for (final entry in _lanes.entries) {
      entry.value.clearPending(drained);
      if (entry.value.inFlight == 0) {
        toRemove.add(entry.key);
      }
    }
    for (final key in toRemove) {
      _lanes.remove(key);
    }
    if (drained.isNotEmpty) {
      final error = _clientClosedError();
      for (final item in drained) {
        item.fail(error);
      }
    }
  }

  _BatchLane _createLane(
    _LaneKey key,
    TerraScaleTransport transport,
    Uri sendUri,
    Uri batchUri,
    Uri ackUri,
    Uri ackBatchUri,
  ) {
    final lane = _BatchLane(key, transport, sendUri, batchUri, ackUri, ackBatchUri);
    _lanes[key] = lane;
    return lane;
  }

  List<_PendingItem>? _popBatch(_BatchLane lane) {
    while (lane.pendingCount > 0 && lane.firstPending.cancelled) {
      lane.removeFirstPending();
    }
    if (lane.pendingCount == 0) {
      return null;
    }
    final first = lane.firstPending;
    if (first.payloadBytes.length > maxAutoBatchBytes) {
      lane.removeFirstPending();
      return <_PendingItem>[first];
    }
    final batch = <_PendingItem>[];
    var totalBytes = _batchPrefix.length + _batchSuffix.length;
    final seenAckIds = lane.key.isAck ? <String>{} : null;
    final deferredDuplicates = lane.key.isAck ? <_PendingItem>[] : null;
    while (lane.pendingCount > 0 && batch.length < maxQueueBatch) {
      final head = lane.firstPending;
      if (head.cancelled) {
        lane.removeFirstPending();
        continue;
      }
      if (batch.isNotEmpty && head.payloadBytes.length > maxAutoBatchBytes) {
        break;
      }
      final added = head.payloadBytes.length + (batch.isNotEmpty ? 1 : 0);
      if (batch.isNotEmpty && totalBytes + added > maxAutoBatchBytes) {
        break;
      }
      lane.removeFirstPending();
      final ackId = head.ackId;
      if (seenAckIds != null && ackId != null && !seenAckIds.add(ackId)) {
        deferredDuplicates!.add(head);
        continue;
      }
      batch.add(head);
      totalBytes += added;
    }
    if (deferredDuplicates != null && deferredDuplicates.isNotEmpty) {
      final remaining = <_PendingItem>[...deferredDuplicates];
      for (var i = lane.pendingStart; i < lane.pending.length; i++) {
        remaining.add(lane.pending[i]);
      }
      lane.pending
        ..clear()
        ..addAll(remaining);
      lane.pendingStart = 0;
    }
    return batch.isEmpty ? null : batch;
  }

  void _onBatchFinished(_BatchLane lane) {
    lane.inFlight--;
    final next = _closed ? null : _popBatch(lane);
    if (next != null) {
      lane.inFlight++;
      unawaited(_dispatch(lane, next));
    } else if (lane.inFlight == 0 && lane.pendingCount == 0) {
      _lanes.remove(lane.key);
    }
  }

  Future<void> _dispatch(_BatchLane lane, List<_PendingItem> items) async {
    try {
      if (lane.key.isAck) {
        await _executeAckBatch(lane, items);
      } else {
        await _executeSendBatch(lane, items);
      }
    } finally {
      _onBatchFinished(lane);
    }
  }

  Future<void> _executeSendBatch(_BatchLane lane, List<_PendingItem> items) async {
    final live = _filterLive(items);
    if (live.isEmpty) {
      return;
    }
    if (live.length == 1) {
      await _sendSingle(lane, live[0] as _PendingSend);
      return;
    }
    final body = _buildBatchBody(live);
    try {
      final json = await lane.transport.requestJsonObjectBytes(
        method: 'POST',
        path: '${lane.key.queuePath}/batch',
        prebuiltUri: lane.batchUri,
        bodyBytes: body,
        idempotent: lane.key.idempotent,
        expectedRevision: lane.key.revision,
      );
      final raw = json['messages'];
      if (raw is! List<Object?> || raw.length != live.length) {
        final err = queueParseError(
          'Batch response count did not match request count ${live.length}.',
          json,
        );
        for (final item in live) {
          item.fail(err);
        }
        return;
      }
      for (var i = 0; i < live.length; i++) {
        final send = live[i] as _PendingSend;
        if (!send.completer.isCompleted) {
          send.completer.complete(
            QueueSent.fromJson(requireQueueMap(raw[i], 'batch.messages[]')),
          );
        }
      }
    } on TerraScaleError catch (error) {
      if (_isContentValidationError(error)) {
        await _fallbackSendIndividually(lane, live);
      } else {
        for (final item in live) {
          item.fail(error);
        }
      }
    } catch (cause) {
      final err = TerraScaleError(
        kind: TerraScaleErrorKind.network,
        code: 'network_error',
        message: 'Batch request failed: $cause',
        cause: cause,
      );
      for (final item in live) {
        item.fail(err);
      }
    }
  }

  Future<void> _executeAckBatch(_BatchLane lane, List<_PendingItem> items) async {
    final live = _filterLive(items);
    if (live.isEmpty) {
      return;
    }
    if (live.length == 1) {
      await _ackSingle(lane, live[0] as _PendingAck);
      return;
    }
    final body = _buildBatchBody(live);
    try {
      final json = await lane.transport.requestJsonObjectBytes(
        method: 'POST',
        path: '${lane.key.queuePath}/ack/batch',
        prebuiltUri: lane.ackBatchUri,
        bodyBytes: body,
        idempotent: false,
        expectedRevision: lane.key.revision,
      );
      final resp = QueueAckBatchResponse.fromJson(json);
      final lostSet = resp.lost.isEmpty ? null : resp.lost.toSet();
      for (final item in live) {
        final ack = item as _PendingAck;
        if (!ack.completer.isCompleted) {
          if (lostSet != null && lostSet.contains(ack.id)) {
            ack.completer.completeError(_leaseLostError());
          } else {
            ack.completer.complete(QueueMutation(id: ack.id));
          }
        }
      }
    } on TerraScaleError catch (error) {
      if (_isContentValidationError(error)) {
        await _fallbackAckIndividually(lane, live);
      } else {
        for (final item in live) {
          item.fail(error);
        }
      }
    } catch (cause) {
      final err = TerraScaleError(
        kind: TerraScaleErrorKind.network,
        code: 'network_error',
        message: 'Batch ack request failed: $cause',
        cause: cause,
      );
      for (final item in live) {
        item.fail(err);
      }
    }
  }

  Future<void> _fallbackSendIndividually(_BatchLane lane, List<_PendingItem> items) async {
    var next = 0;
    final workers = math.min(4, items.length);
    await Future.wait<void>(
      List<Future<void>>.generate(workers, (_) async {
        while (true) {
          final i = next++;
          if (i >= items.length) {
            return;
          }
          final item = items[i] as _PendingSend;
          if (!item.cancelled) {
            await _sendSingle(lane, item);
          }
        }
      }),
    );
  }

  Future<void> _fallbackAckIndividually(_BatchLane lane, List<_PendingItem> items) async {
    var next = 0;
    final workers = math.min(4, items.length);
    await Future.wait<void>(
      List<Future<void>>.generate(workers, (_) async {
        while (true) {
          final i = next++;
          if (i >= items.length) {
            return;
          }
          final item = items[i] as _PendingAck;
          if (!item.cancelled) {
            await _ackSingle(lane, item);
          }
        }
      }),
    );
  }

  Future<void> _sendSingle(_BatchLane lane, _PendingSend item) async {
    try {
      final json = await lane.transport.requestJsonObjectBytes(
        method: 'POST',
        path: '${lane.key.queuePath}/send',
        prebuiltUri: lane.sendUri,
        bodyBytes: item.payloadBytes,
        idempotent: lane.key.idempotent,
        expectedRevision: lane.key.revision,
      );
      if (!item.completer.isCompleted) {
        item.completer.complete(QueueSent.fromJson(json));
      }
    } on TerraScaleError catch (error) {
      item.fail(error);
    } catch (cause) {
      item.fail(
        TerraScaleError(
          kind: TerraScaleErrorKind.network,
          code: 'network_error',
          message: 'Send request failed: $cause',
          cause: cause,
        ),
      );
    }
  }

  Future<void> _ackSingle(_BatchLane lane, _PendingAck item) async {
    try {
      final json = await lane.transport.requestJsonObjectBytes(
        method: 'POST',
        path: '${lane.key.queuePath}/ack',
        prebuiltUri: lane.ackUri,
        bodyBytes: item.payloadBytes,
        idempotent: false,
        expectedRevision: lane.key.revision,
      );
      if (!item.completer.isCompleted) {
        item.completer.complete(QueueMutation.fromJson(json));
      }
    } on TerraScaleError catch (error) {
      item.fail(error);
    } catch (cause) {
      item.fail(
        TerraScaleError(
          kind: TerraScaleErrorKind.network,
          code: 'network_error',
          message: 'Ack request failed: $cause',
          cause: cause,
        ),
      );
    }
  }

  List<_PendingItem> _filterLive(List<_PendingItem> items) {
    var anyCancelled = false;
    for (final item in items) {
      if (item.cancelled) {
        anyCancelled = true;
        break;
      }
    }
    if (!anyCancelled) {
      return items;
    }
    return <_PendingItem>[
      for (final item in items)
        if (!item.cancelled) item,
    ];
  }

  Uint8List _buildBatchBody(List<_PendingItem> items) {
    var total = _batchPrefix.length + _batchSuffix.length;
    for (var i = 0; i < items.length; i++) {
      total += items[i].payloadBytes.length + (i > 0 ? 1 : 0);
    }
    final out = Uint8List(total);
    var pos = 0;
    out.setRange(pos, pos + _batchPrefix.length, _batchPrefix);
    pos += _batchPrefix.length;
    for (var i = 0; i < items.length; i++) {
      if (i > 0) {
        out[pos++] = 0x2C;
      }
      final bytes = items[i].payloadBytes;
      out.setRange(pos, pos + bytes.length, bytes);
      pos += bytes.length;
    }
    out.setRange(pos, pos + _batchSuffix.length, _batchSuffix);
    return out;
  }

  bool _isContentValidationError(TerraScaleError error) {
    return error.kind == TerraScaleErrorKind.http &&
        (error.status == 400 || error.status == 413);
  }
}
