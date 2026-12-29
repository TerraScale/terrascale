import 'errors.dart';
import 'path.dart';

const bool _isJs = identical(0, 0.0);
const String _projectsPrefix = '/projects/';
const String _databasesSegment = '/databases/';

String bookmarkScope(String path) {
  final len = path.length;
  var pos = 0;
  var projStart = 0;
  var projEnd = 0;
  if (len > 10 && path.startsWith(_projectsPrefix)) {
    projStart = 10;
    final slash = path.indexOf('/', projStart);
    if (slash < 0 || slash == projStart) {
      return '';
    }
    final q = path.indexOf('?', projStart);
    if (q >= 0 && q < slash) {
      return '';
    }
    projEnd = slash;
    pos = slash;
  }
  if (!path.startsWith(_databasesSegment, pos)) {
    return '';
  }
  final dbStart = pos + 11;
  if (dbStart >= len) {
    return '';
  }
  var dbEnd = dbStart;
  while (dbEnd < len) {
    final c = path.codeUnitAt(dbEnd);
    if (c == 0x2F || c == 0x3F) {
      break;
    }
    dbEnd++;
  }
  if (dbEnd == dbStart) {
    return '';
  }
  final db = path.substring(dbStart, dbEnd);
  if (projEnd == 0) {
    return '/$db';
  }
  return '${path.substring(projStart, projEnd)}/$db';
}

final class _BookmarkMark {
  const _BookmarkMark(this.raw, this.seq, this.hlc);

  final String raw;
  final int seq;
  final int hlc;
}

bool _isWhitespace(int code) => code <= 0x20 || code == 0xA0 || code == 0xFEFF;

String _trimFast(String raw) {
  final len = raw.length;
  if (len == 0) {
    return raw;
  }
  final first = raw.codeUnitAt(0);
  final last = raw.codeUnitAt(len - 1);
  if (!_isWhitespace(first) && !_isWhitespace(last)) {
    return raw;
  }
  return raw.trim();
}

int? _parseNonNegativeInt(String value, int start, int end) {
  final digits = end - start;
  if (digits <= 0) {
    return null;
  }
  final maxDirect = _isJs ? 15 : 18;
  if (digits <= maxDirect || (!_isJs && digits == 19 && value.codeUnitAt(start) <= 0x38)) {
    var result = 0;
    for (var i = start; i < end; i++) {
      final d = value.codeUnitAt(i) - 0x30;
      if (d < 0 || d > 9) {
        return null;
      }
      result = result * 10 + d;
    }
    return result;
  }
  for (var i = start; i < end; i++) {
    final d = value.codeUnitAt(i) - 0x30;
    if (d < 0 || d > 9) {
      return null;
    }
  }
  final parsed = int.tryParse(value.substring(start, end));
  return parsed != null && parsed >= 0 ? parsed : null;
}

_BookmarkMark? _toBookmarkMark(String? raw, {bool alreadyTrimmed = false, bool alreadyValidated = false}) {
  if (raw == null) {
    return null;
  }
  final trimmed = alreadyTrimmed ? raw : _trimFast(raw);
  final len = trimmed.length;
  if (len == 0 || (!alreadyValidated && !isValidHeaderValue(trimmed))) {
    return null;
  }
  var i = len - 1;
  while (i >= 0) {
    final c = trimmed.codeUnitAt(i);
    if (c < 0x30 || c > 0x39) {
      break;
    }
    i--;
  }
  if (i <= 0 || i == len - 1 || trimmed.codeUnitAt(i) != 0x3A) {
    return null;
  }
  final hlcStart = i + 1;
  final seqEnd = i;
  i--;
  while (i >= 0) {
    final c = trimmed.codeUnitAt(i);
    if (c < 0x30 || c > 0x39) {
      break;
    }
    i--;
  }
  if (i <= 0 || i == seqEnd - 1 || trimmed.codeUnitAt(i) != 0x3A) {
    return null;
  }
  final seqStart = i + 1;
  final seq = _parseNonNegativeInt(trimmed, seqStart, seqEnd);
  if (seq == null) {
    return null;
  }
  final hlc = _parseNonNegativeInt(trimmed, hlcStart, len);
  if (hlc == null) {
    return null;
  }
  return _BookmarkMark(trimmed, seq, hlc);
}

_BookmarkMark? _newerMark(_BookmarkMark? left, _BookmarkMark? right) {
  if (left == null) {
    return right;
  }
  if (right == null) {
    return left;
  }
  if (right.hlc > left.hlc || (right.hlc == left.hlc && right.seq > left.seq)) {
    return right;
  }
  return left;
}

final class BookmarkState {
  BookmarkState([String? initial]) {
    setBookmark(initial);
  }

  final Map<String, _BookmarkMark> _marks = <String, _BookmarkMark>{};
  _BookmarkMark? _pinned;
  _BookmarkMark? _latest;

  String? get bookmark => _latest?.raw;

  void setBookmark(String? raw) {
    if (raw == null) {
      clear();
      return;
    }
    final trimmed = _trimFast(raw);
    if (trimmed.isEmpty) {
      clear();
      return;
    }
    if (!isValidHeaderValue(trimmed)) {
      throw TerraScaleError(
        kind: TerraScaleErrorKind.invalid,
        code: 'invalid_request',
        message: 'The bookmark is not a valid HTTP header value.',
      );
    }
    final mark = _toBookmarkMark(trimmed, alreadyTrimmed: true, alreadyValidated: true);
    _pinned = mark;
    _latest = mark;
    if (mark == null) {
      _marks.clear();
    }
  }

  void clear() {
    _pinned = null;
    _latest = null;
    _marks.clear();
  }

  String? forScope(String scope) {
    final mark = _newerMark(_marks[scope], _pinned);
    return mark?.raw;
  }

  void observe(String? raw, String scope) {
    if (raw == null || raw.isEmpty) {
      return;
    }
    final current = _marks[scope];
    if (current != null && raw == current.raw) {
      return;
    }
    final mark = _toBookmarkMark(raw);
    if (mark == null) {
      return;
    }
    if (current == null || mark.hlc > current.hlc || (mark.hlc == current.hlc && mark.seq > current.seq)) {
      _marks[scope] = mark;
      final latest = _latest;
      if (latest == null || mark.hlc > latest.hlc || (mark.hlc == latest.hlc && mark.seq > latest.seq)) {
        _latest = mark;
      }
    }
  }
}
