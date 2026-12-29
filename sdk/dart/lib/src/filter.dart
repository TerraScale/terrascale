import 'dart:collection';

import 'expression.dart';
import 'models.dart';

enum FilterOperator {
  eq('Eq'),
  neq('Neq'),
  gt('Gt'),
  gte('Gte'),
  lt('Lt'),
  lte('Lte'),
  inList('In'),
  notIn('NotIn'),
  contains('Contains'),
  iContains('IContains'),
  startsWith('StartsWith'),
  endsWith('EndsWith'),
  arrayContains('ArrayContains'),
  isNull('IsNull'),
  exists('Exists'),
  and('And'),
  or('Or'),
  not('Not'),
  relation('Relation');

  const FilterOperator(this.wireValue);

  final String wireValue;
}

final class _FilterChain {
  const _FilterChain(this.prev, this.node, this.length, {this.base, this.first});

  final _FilterChain? prev;
  final FilterNode node;
  final int length;
  final List<FilterNode>? base;
  final FilterNode? first;

  List<FilterNode> materialize() {
    final result = List<FilterNode>.filled(length, node, growable: false);
    var idx = length - 1;
    _FilterChain? cur = this;
    while (cur != null) {
      result[idx--] = cur.node;
      final b = cur.base;
      if (b != null) {
        for (var i = b.length - 1; i >= 0; i--) {
          result[idx--] = b[i];
        }
        break;
      }
      final f = cur.first;
      if (f != null) {
        result[idx] = f;
        break;
      }
      cur = cur.prev;
    }
    return UnmodifiableListView<FilterNode>(result);
  }
}

final class FilterNode {
  FilterNode({
    required this.op,
    this.field,
    this.value,
    this.hasValue = false,
    List<FilterNode>? children,
    this.relationName,
    this.relationFilter,
    List<String>? fields,
    List<Expr>? args,
  })  : _children = children == null ? null : List<FilterNode>.unmodifiable(children),
        _chain = null,
        fields = fields == null ? null : List<String>.unmodifiable(fields),
        args = args == null ? null : List<Expr>.unmodifiable(args);

  FilterNode._leaf(this.op, this.field, this.value, this.hasValue)
      : _children = null,
        _chain = null,
        relationName = null,
        relationFilter = null,
        fields = null,
        args = null;

  FilterNode._chained(this.op, _FilterChain chain)
      : field = null,
        value = null,
        hasValue = false,
        _children = null,
        _chain = chain,
        relationName = null,
        relationFilter = null,
        fields = null,
        args = null;

  FilterNode._raw({
    required this.op,
    this.value,
    this.hasValue = false,
    this.relationName,
    this.relationFilter,
    this.fields,
    this.args,
  })  : field = null,
        _children = null,
        _chain = null;

  final FilterOperator op;
  final String? field;
  final Object? value;
  final bool hasValue;
  List<FilterNode>? _children;
  final _FilterChain? _chain;
  final String? relationName;
  final FilterNode? relationFilter;
  final List<String>? fields;
  final List<Expr>? args;

  List<FilterNode>? get children {
    final existing = _children;
    if (existing != null) {
      return existing;
    }
    final chain = _chain;
    if (chain != null) {
      final materialized = chain.materialize();
      _children = materialized;
      return materialized;
    }
    return null;
  }

  JsonMap toJson() {
    final map = <String, Object?>{'op': op.wireValue};
    if (field != null) {
      map['field'] = field;
    }
    if (fields != null) {
      map['fields'] = fields;
    }
    if (hasValue) {
      map['value'] = normalizeFilterValue(value);
    }
    if (args != null) {
      map['args'] = args!.map((arg) => arg.toJson()).toList(growable: false);
    }
    final kids = children;
    if (kids != null) {
      map['children'] = kids.map((child) => child.toJson()).toList(growable: false);
    }
    if (relationName != null) {
      map['relationName'] = relationName;
    }
    if (relationFilter != null) {
      map['relationFilter'] = relationFilter!.toJson();
    }
    return map;
  }
}

abstract final class Filter {
  static FilterNode eq(String field, Object? value) =>
      FilterNode._leaf(FilterOperator.eq, field, value, true);

  static FilterNode neq(String field, Object? value) =>
      FilterNode._leaf(FilterOperator.neq, field, value, true);

  static FilterNode gt(String field, Object value) =>
      FilterNode._leaf(FilterOperator.gt, field, value, true);

  static FilterNode gte(String field, Object value) =>
      FilterNode._leaf(FilterOperator.gte, field, value, true);

  static FilterNode lt(String field, Object value) =>
      FilterNode._leaf(FilterOperator.lt, field, value, true);

  static FilterNode lte(String field, Object value) =>
      FilterNode._leaf(FilterOperator.lte, field, value, true);

  static FilterNode inList(String field, List<Object?> values) =>
      FilterNode._leaf(FilterOperator.inList, field, List<Object?>.unmodifiable(values), true);

  static FilterNode notIn(String field, List<Object?> values) =>
      FilterNode._leaf(FilterOperator.notIn, field, List<Object?>.unmodifiable(values), true);

  static FilterNode inGroups(List<String> fields, List<List<Object?>> groups) => _groups(FilterOperator.inList, fields, groups);

  static FilterNode notInGroups(List<String> fields, List<List<Object?>> groups) => _groups(FilterOperator.notIn, fields, groups);

  static FilterNode _groups(FilterOperator op, List<String> fields, List<List<Object?>> groups) {
    if (fields.isEmpty) {
      throw ArgumentError.value(fields, 'fields', 'At least one field is required.');
    }
    for (final group in groups) {
      if (group.length != fields.length) {
        throw ArgumentError.value(groups, 'groups', 'Each group needs one value per field.');
      }
    }
    return FilterNode._raw(
      op: op,
      fields: List<String>.unmodifiable(fields),
      value: List<Object?>.unmodifiable(groups.map((group) => List<Object?>.unmodifiable(group))),
      hasValue: true,
    );
  }

  static FilterNode contains(String field, String value) =>
      FilterNode._leaf(FilterOperator.contains, field, value, true);

  static FilterNode iContains(String field, String value) =>
      FilterNode._leaf(FilterOperator.iContains, field, value, true);

  static FilterNode startsWith(String field, String value) =>
      FilterNode._leaf(FilterOperator.startsWith, field, value, true);

  static FilterNode endsWith(String field, String value) =>
      FilterNode._leaf(FilterOperator.endsWith, field, value, true);

  static FilterNode arrayContains(String field, Object? value) =>
      FilterNode._leaf(FilterOperator.arrayContains, field, value, true);

  static FilterNode isNull(String field) => FilterNode._leaf(FilterOperator.isNull, field, null, false);

  static FilterNode isNotNull(String field) =>
      FilterNode._leaf(FilterOperator.isNull, field, false, true);

  static FilterNode exists(String field, {bool present = true}) =>
      FilterNode._leaf(FilterOperator.exists, field, present, true);

  static FilterNode and(List<FilterNode> nodes) =>
      FilterNode(op: FilterOperator.and, children: nodes);

  static FilterNode or(List<FilterNode> nodes) =>
      FilterNode(op: FilterOperator.or, children: nodes);

  static FilterNode not(FilterNode node) =>
      FilterNode._chained(FilterOperator.not, _FilterChain(null, node, 1));

  static FilterNode relation(String name, {FilterNode? where}) =>
      FilterNode._raw(op: FilterOperator.relation, relationName: name, relationFilter: where);

  static FilterNode withArgs(FilterOperator op, List<Expr> args) => FilterNode(op: op, args: args);

  static FilterNode compare(FilterOperator op, Expr left, Expr right) =>
      FilterNode._raw(op: op, args: UnmodifiableListView<Expr>(List<Expr>.of(<Expr>[left, right], growable: false)));

  static FilterNode compareFields(FilterOperator op, String left, String right) =>
      compare(op, Expr.field(left), Expr.field(right));

  static FilterNode between(String field, Object low, Object high) =>
      betweenExpr(Expr.field(field), Expr.value(low), Expr.value(high));

  static FilterNode betweenExpr(Expr subject, Expr low, Expr high) =>
      FilterNode._raw(op: FilterOperator.and, args: List<Expr>.unmodifiable(<Expr>[Expr.apply('Between', <Expr>[subject, low, high])]));

  static FilterNode isEmpty(String field) =>
      FilterNode._raw(op: FilterOperator.and, args: List<Expr>.unmodifiable(<Expr>[Expr.apply('IsEmpty', <Expr>[Expr.field(field)])]));

  static FilterNode isJsonNull(String field) => _typeOf(field, 'null');

  static FilterNode isMissing(String field) => _typeOf(field, 'missing');

  static FilterNode _typeOf(String field, String type) =>
      compare(FilterOperator.eq, Expr.typeOf(Expr.field(field)), Expr.value(type));
}

FilterNode combineFilters(FilterOperator op, FilterNode? left, FilterNode right) {
  if (left == null) {
    return right;
  }
  if (left.op == op) {
    final chain = left._chain;
    if (chain != null) {
      return FilterNode._chained(op, _FilterChain(chain, right, chain.length + 1));
    }
    final kids = left._children;
    if (kids != null) {
      return FilterNode._chained(op, _FilterChain(null, right, kids.length + 1, base: kids));
    }
  }
  return FilterNode._chained(op, _FilterChain(null, right, 2, first: left));
}

Object? normalizeFilterValue(Object? value) {
  if (value == null) {
    return null;
  }
  if (value is DateTime) {
    return value.toUtc().toIso8601String();
  }
  if (value is List<Object?>) {
    return value.map(normalizeFilterValue).toList(growable: false);
  }
  if (value is Map<Object?, Object?>) {
    final normalized = <String, Object?>{};
    for (final entry in value.entries) {
      normalized[entry.key.toString()] = normalizeFilterValue(entry.value);
    }
    return normalized;
  }
  return value;
}

bool writeCanonicalFilterJson(StringBuffer out, FilterNode node) {
  out.write('{');
  var comma = false;
  final args = node.args;
  if (args != null) {
    out.write('"args":[');
    for (var i = 0; i < args.length; i++) {
      if (i > 0) {
        out.write(',');
      }
      if (!writeCanonicalJsonValue(out, args[i].toJson())) {
        return false;
      }
    }
    out.write(']');
    comma = true;
  }
  final chain = node._chain;
  final kids = node._children;
  if (chain != null || kids != null) {
    if (comma) {
      out.write(',');
    }
    out.write('"children":[');
    if (chain != null) {
      if (!_writeChainChildren(out, chain)) {
        return false;
      }
    } else {
      for (var i = 0; i < kids!.length; i++) {
        if (i > 0) {
          out.write(',');
        }
        if (!writeCanonicalFilterJson(out, kids[i])) {
          return false;
        }
      }
    }
    out.write(']');
    comma = true;
  }
  final field = node.field;
  if (field != null) {
    if (comma) {
      out.write(',');
    }
    out.write('"field":');
    writeJsonString(out, field);
    comma = true;
  }
  final fields = node.fields;
  if (fields != null) {
    if (comma) {
      out.write(',');
    }
    out.write('"fields":[');
    for (var i = 0; i < fields.length; i++) {
      if (i > 0) {
        out.write(',');
      }
      writeJsonString(out, fields[i]);
    }
    out.write(']');
    comma = true;
  }
  if (comma) {
    out.write(',');
  }
  out.write('"op":"');
  out.write(node.op.wireValue);
  out.write('"');
  final relationFilter = node.relationFilter;
  if (relationFilter != null) {
    out.write(',"relationFilter":');
    if (!writeCanonicalFilterJson(out, relationFilter)) {
      return false;
    }
  }
  final relationName = node.relationName;
  if (relationName != null) {
    out.write(',"relationName":');
    writeJsonString(out, relationName);
  }
  if (node.hasValue) {
    out.write(',"value":');
    if (!writeCanonicalJsonValue(out, node.value)) {
      return false;
    }
  }
  out.write('}');
  return true;
}

bool _writeChainChildren(StringBuffer out, _FilterChain chain) {
  if (chain.length > 64) {
    final list = chain.materialize();
    for (var i = 0; i < list.length; i++) {
      if (i > 0) {
        out.write(',');
      }
      if (!writeCanonicalFilterJson(out, list[i])) {
        return false;
      }
    }
    return true;
  }
  return _writeChainRec(out, chain);
}

bool _writeChainRec(StringBuffer out, _FilterChain chain) {
  final b = chain.base;
  if (b != null) {
    for (var i = 0; i < b.length; i++) {
      if (i > 0) {
        out.write(',');
      }
      if (!writeCanonicalFilterJson(out, b[i])) {
        return false;
      }
    }
    if (b.isNotEmpty) {
      out.write(',');
    }
    return writeCanonicalFilterJson(out, chain.node);
  }
  final f = chain.first;
  if (f != null) {
    if (!writeCanonicalFilterJson(out, f)) {
      return false;
    }
    out.write(',');
    return writeCanonicalFilterJson(out, chain.node);
  }
  final p = chain.prev;
  if (p != null) {
    if (!_writeChainRec(out, p)) {
      return false;
    }
    out.write(',');
  }
  return writeCanonicalFilterJson(out, chain.node);
}

bool writeCanonicalJsonValue(StringBuffer out, Object? value) {
  if (value == null) {
    out.write('null');
    return true;
  }
  if (value is String) {
    writeJsonString(out, value);
    return true;
  }
  if (value is bool) {
    out.write(value ? 'true' : 'false');
    return true;
  }
  if (value is int) {
    out.write(value);
    return true;
  }
  if (value is double) {
    if (value.isFinite) {
      out.write(value);
    } else {
      out.write('null');
    }
    return true;
  }
  if (value is DateTime) {
    writeJsonString(out, value.toUtc().toIso8601String());
    return true;
  }
  if (value is List<Object?>) {
    out.write('[');
    for (var i = 0; i < value.length; i++) {
      if (i > 0) {
        out.write(',');
      }
      if (!writeCanonicalJsonValue(out, value[i])) {
        return false;
      }
    }
    out.write(']');
    return true;
  }
  if (value is Map<Object?, Object?>) {
    final len = value.length;
    if (len == 0) {
      out.write('{}');
      return true;
    }
    if (len == 1) {
      final entry = value.entries.first;
      final k = entry.key;
      if (k is! String) {
        return false;
      }
      out.write('{');
      writeJsonString(out, k);
      out.write(':');
      if (!writeCanonicalJsonValue(out, entry.value)) {
        return false;
      }
      out.write('}');
      return true;
    }
    final keys = List<String>.filled(len, '', growable: false);
    var idx = 0;
    for (final rawKey in value.keys) {
      if (rawKey is! String) {
        return false;
      }
      keys[idx++] = rawKey;
    }
    keys.sort();
    out.write('{');
    for (var i = 0; i < len; i++) {
      if (i > 0) {
        out.write(',');
      }
      final key = keys[i];
      writeJsonString(out, key);
      out.write(':');
      if (!writeCanonicalJsonValue(out, value[key])) {
        return false;
      }
    }
    out.write('}');
    return true;
  }
  return false;
}

void writeJsonString(StringBuffer out, String value) {
  final len = value.length;
  var runStart = 0;
  out.write('"');
  for (var i = 0; i < len; i++) {
    final code = value.codeUnitAt(i);
    if (code >= 0x20 && code != 0x22 && code != 0x5C) {
      continue;
    }
    if (i > runStart) {
      out.write(value.substring(runStart, i));
    }
    switch (code) {
      case 0x22:
        out.write(r'\"');
      case 0x5C:
        out.write(r'\\');
      case 0x08:
        out.write(r'\b');
      case 0x09:
        out.write(r'\t');
      case 0x0A:
        out.write(r'\n');
      case 0x0C:
        out.write(r'\f');
      case 0x0D:
        out.write(r'\r');
      default:
        out.write(r'\u00');
        final hi = (code >> 4) & 0xF;
        final lo = code & 0xF;
        out.writeCharCode(hi < 10 ? 0x30 + hi : 0x57 + hi);
        out.writeCharCode(lo < 10 ? 0x30 + lo : 0x57 + lo);
    }
    runStart = i + 1;
  }
  if (runStart == 0) {
    out.write(value);
  } else if (runStart < len) {
    out.write(value.substring(runStart, len));
  }
  out.write('"');
}
