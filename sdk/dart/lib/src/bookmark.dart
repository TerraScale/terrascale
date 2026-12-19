import 'errors.dart';
import 'path.dart';

final RegExp _bookmarkPattern = RegExp(r'^(.+):([0-9]+):([0-9]+)$', dotAll: true);
final RegExp _databaseScopePattern = RegExp(r'^(?:/projects/([^/?]+))?/databases/([^/?]+)');

String bookmarkScope(String path) {
  final match = _databaseScopePattern.firstMatch(path);
  if (match == null) {
    return '';
  }
  return '${match.group(1) ?? ''}/${match.group(2) ?? ''}';
}

final class _ParsedBookmark {
  const _ParsedBookmark(this.originNode, this.seq, this.hlc);

  final String originNode;
  final int seq;
  final int hlc;
}

final class _BookmarkMark {
  const _BookmarkMark(this.raw, this.parsed);

  final String raw;
  final _ParsedBookmark parsed;
}

_ParsedBookmark? _parseBookmark(String? raw) {
  if (raw == null) {
    return null;
  }
  final trimmed = raw.trim();
  if (trimmed.isEmpty || !isValidHeaderValue(trimmed)) {
    return null;
  }
  final match = _bookmarkPattern.firstMatch(trimmed);
  if (match == null) {
    return null;
  }
  final seq = int.tryParse(match.group(2)!);
  final hlc = int.tryParse(match.group(3)!);
  if (seq == null || hlc == null || seq < 0 || hlc < 0) {
    return null;
  }
  return _ParsedBookmark(match.group(1)!, seq, hlc);
}

bool _isNewerBookmark(_ParsedBookmark candidate, _ParsedBookmark? current) {
  if (current == null) {
    return true;
  }
  return candidate.hlc > current.hlc || (candidate.hlc == current.hlc && candidate.seq > current.seq);
}

_BookmarkMark? _toBookmarkMark(String? raw) {
  final parsed = _parseBookmark(raw);
  if (parsed == null || raw == null) {
    return null;
  }
  return _BookmarkMark(raw.trim(), parsed);
}

_BookmarkMark? _newerMark(_BookmarkMark? left, _BookmarkMark? right) {
  if (left == null) {
    return right;
  }
  if (right == null || !_isNewerBookmark(right.parsed, left.parsed)) {
    return left;
  }
  return right;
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
    final trimmed = raw.trim();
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
    final mark = _toBookmarkMark(trimmed);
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
    if (mark != null && identical(_newerMark(current, mark), mark)) {
      _marks[scope] = mark;
      _latest = _newerMark(_latest, mark);
    }
  }
}
