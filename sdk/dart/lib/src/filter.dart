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
  })  : children = children == null ? null : List<FilterNode>.unmodifiable(children),
        fields = fields == null ? null : List<String>.unmodifiable(fields),
        args = args == null ? null : List<Expr>.unmodifiable(args);

  final FilterOperator op;
  final String? field;
  final Object? value;
  final bool hasValue;
  final List<FilterNode>? children;
  final String? relationName;
  final FilterNode? relationFilter;
  final List<String>? fields;
  final List<Expr>? args;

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
    if (children != null) {
      map['children'] = children!.map((child) => child.toJson()).toList(growable: false);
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
      FilterNode(op: FilterOperator.eq, field: field, value: value, hasValue: true);

  static FilterNode neq(String field, Object? value) =>
      FilterNode(op: FilterOperator.neq, field: field, value: value, hasValue: true);

  static FilterNode gt(String field, Object value) =>
      FilterNode(op: FilterOperator.gt, field: field, value: value, hasValue: true);

  static FilterNode gte(String field, Object value) =>
      FilterNode(op: FilterOperator.gte, field: field, value: value, hasValue: true);

  static FilterNode lt(String field, Object value) =>
      FilterNode(op: FilterOperator.lt, field: field, value: value, hasValue: true);

  static FilterNode lte(String field, Object value) =>
      FilterNode(op: FilterOperator.lte, field: field, value: value, hasValue: true);

  static FilterNode inList(String field, List<Object?> values) =>
      FilterNode(op: FilterOperator.inList, field: field, value: List<Object?>.unmodifiable(values), hasValue: true);

  static FilterNode notIn(String field, List<Object?> values) =>
      FilterNode(op: FilterOperator.notIn, field: field, value: List<Object?>.unmodifiable(values), hasValue: true);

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
    return FilterNode(
      op: op,
      fields: fields,
      value: List<Object?>.unmodifiable(groups.map((group) => List<Object?>.unmodifiable(group))),
      hasValue: true,
    );
  }

  static FilterNode contains(String field, String value) =>
      FilterNode(op: FilterOperator.contains, field: field, value: value, hasValue: true);

  static FilterNode iContains(String field, String value) =>
      FilterNode(op: FilterOperator.iContains, field: field, value: value, hasValue: true);

  static FilterNode startsWith(String field, String value) =>
      FilterNode(op: FilterOperator.startsWith, field: field, value: value, hasValue: true);

  static FilterNode endsWith(String field, String value) =>
      FilterNode(op: FilterOperator.endsWith, field: field, value: value, hasValue: true);

  static FilterNode arrayContains(String field, Object? value) =>
      FilterNode(op: FilterOperator.arrayContains, field: field, value: value, hasValue: true);

  static FilterNode isNull(String field) => FilterNode(op: FilterOperator.isNull, field: field);

  static FilterNode isNotNull(String field) =>
      FilterNode(op: FilterOperator.isNull, field: field, value: false, hasValue: true);

  static FilterNode exists(String field, {bool present = true}) =>
      FilterNode(op: FilterOperator.exists, field: field, value: present, hasValue: true);

  static FilterNode and(List<FilterNode> nodes) =>
      FilterNode(op: FilterOperator.and, children: nodes);

  static FilterNode or(List<FilterNode> nodes) =>
      FilterNode(op: FilterOperator.or, children: nodes);

  static FilterNode not(FilterNode node) =>
      FilterNode(op: FilterOperator.not, children: <FilterNode>[node]);

  static FilterNode relation(String name, {FilterNode? where}) =>
      FilterNode(op: FilterOperator.relation, relationName: name, relationFilter: where);

  static FilterNode withArgs(FilterOperator op, List<Expr> args) => FilterNode(op: op, args: args);

  static FilterNode compare(FilterOperator op, Expr left, Expr right) => FilterNode(op: op, args: <Expr>[left, right]);

  static FilterNode compareFields(FilterOperator op, String left, String right) =>
      compare(op, Expr.field(left), Expr.field(right));

  static FilterNode between(String field, Object low, Object high) =>
      betweenExpr(Expr.field(field), Expr.value(low), Expr.value(high));

  static FilterNode betweenExpr(Expr subject, Expr low, Expr high) =>
      FilterNode(op: FilterOperator.and, args: <Expr>[Expr.apply('Between', <Expr>[subject, low, high])]);

  static FilterNode isEmpty(String field) =>
      FilterNode(op: FilterOperator.and, args: <Expr>[Expr.apply('IsEmpty', <Expr>[Expr.field(field)])]);

  static FilterNode isJsonNull(String field) => _typeOf(field, 'null');

  static FilterNode isMissing(String field) => _typeOf(field, 'missing');

  static FilterNode _typeOf(String field, String type) =>
      compare(FilterOperator.eq, Expr.typeOf(Expr.field(field)), Expr.value(type));
}

FilterNode combineFilters(FilterOperator op, FilterNode? left, FilterNode right) {
  if (left == null) {
    return right;
  }
  if (left.op == op && left.children != null) {
    return FilterNode(op: op, children: <FilterNode>[...left.children!, right]);
  }
  return FilterNode(op: op, children: <FilterNode>[left, right]);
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
