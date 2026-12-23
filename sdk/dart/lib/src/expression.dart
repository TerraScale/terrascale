import 'filter.dart';
import 'models.dart';

enum ExprType {
  text('Text'),
  whole('Whole'),
  real('Real'),
  boolean('Bool'),
  dateTime('DateTime');

  const ExprType(this.wireValue);

  final String wireValue;
}

enum TimeUnit {
  second('second'),
  minute('minute'),
  hour('hour'),
  day('day'),
  week('week'),
  month('month'),
  year('year');

  const TimeUnit(this.wireValue);

  final String wireValue;
}

const bool _numbersShareOneType = identical(0, 0.0);

final class Expr {
  Expr._(this._json);

  final JsonMap _json;

  JsonMap toJson() => _json;

  static Expr field(String name) {
    if (name.isEmpty) {
      throw ArgumentError.value(name, 'name', 'A field name is required.');
    }
    return Expr._(Map<String, Object?>.unmodifiable(<String, Object?>{'field': name}));
  }

  static Expr value(Object? value, {ExprType? type}) {
    final resolved = type ?? _inferType(value);
    final map = <String, Object?>{'value': normalizeFilterValue(value)};
    if (resolved != null) {
      map['type'] = resolved.wireValue;
    }
    return Expr._(Map<String, Object?>.unmodifiable(map));
  }

  static Expr real(num value) => Expr.value(value.toDouble(), type: ExprType.real);

  static ExprType? _inferType(Object? value) {
    if (value is DateTime) {
      return ExprType.dateTime;
    }
    if (!_numbersShareOneType && value is double) {
      return ExprType.real;
    }
    return null;
  }

  static Expr condition(FilterNode node) => Expr._(Map<String, Object?>.unmodifiable(node.toJson()));

  static Expr apply(String op, List<Expr> args) {
    if (op.isEmpty) {
      throw ArgumentError.value(op, 'op', 'A function name is required.');
    }
    return Expr._(
      Map<String, Object?>.unmodifiable(<String, Object?>{
        'op': op,
        'args': List<Object?>.unmodifiable(args.map((arg) => arg.toJson())),
      }),
    );
  }

  static Expr add(List<Expr> args) => _many('Add', args);

  static Expr sub(Expr left, Expr right) => apply('Sub', <Expr>[left, right]);

  static Expr mul(List<Expr> args) => _many('Mul', args);

  static Expr div(Expr left, Expr right) => apply('Div', <Expr>[left, right]);

  static Expr intDiv(Expr left, Expr right) => apply('IntDiv', <Expr>[left, right]);

  static Expr mod(Expr left, Expr right) => apply('Mod', <Expr>[left, right]);

  static Expr neg(Expr arg) => apply('Neg', <Expr>[arg]);

  static Expr abs(Expr arg) => apply('Abs', <Expr>[arg]);

  static Expr round(Expr arg, [int? digits]) {
    if (digits == null) {
      return apply('Round', <Expr>[arg]);
    }
    if (digits < 0 || digits > 15) {
      throw ArgumentError.value(digits, 'digits', 'Digits must be between 0 and 15.');
    }
    return apply('Round', <Expr>[arg, value(digits)]);
  }

  static Expr floor(Expr arg) => apply('Floor', <Expr>[arg]);

  static Expr ceil(Expr arg) => apply('Ceil', <Expr>[arg]);

  static Expr least(List<Expr> args) => _many('Least', args);

  static Expr greatest(List<Expr> args) => _many('Greatest', args);

  static Expr ifElse(Expr condition, Expr then, Expr otherwise) => apply('If', <Expr>[condition, then, otherwise]);

  static Expr coalesce(List<Expr> args) => _many('Coalesce', args);

  static Expr concat(List<Expr> args) => _many('Concat', args);

  static Expr length(Expr arg) => apply('Length', <Expr>[arg]);

  static Expr substring(Expr text, Expr start, [Expr? length]) =>
      apply('Substring', <Expr>[text, start, if (length != null) length]);

  static Expr trim(Expr arg) => apply('Trim', <Expr>[arg]);

  static Expr year(Expr dateTime, {String? zone}) => _part('Year', dateTime, zone);

  static Expr month(Expr dateTime, {String? zone}) => _part('Month', dateTime, zone);

  static Expr day(Expr dateTime, {String? zone}) => _part('Day', dateTime, zone);

  static Expr hour(Expr dateTime, {String? zone}) => _part('Hour', dateTime, zone);

  static Expr minute(Expr dateTime, {String? zone}) => _part('Minute', dateTime, zone);

  static Expr weekday(Expr dateTime, {String? zone}) => _part('Weekday', dateTime, zone);

  static Expr dateTrunc(Expr dateTime, TimeUnit unit, {String? zone}) {
    if (unit == TimeUnit.second) {
      throw ArgumentError.value(unit, 'unit', 'DateTrunc takes year, month, week, day, hour or minute.');
    }
    return apply('DateTrunc', <Expr>[dateTime, value(unit.wireValue), if (zone != null) value(zone)]);
  }

  static Expr dateAdd(Expr dateTime, Expr amount, TimeUnit unit) =>
      apply('DateAdd', <Expr>[dateTime, amount, value(unit.wireValue)]);

  static Expr dateDiff(Expr from, Expr to, TimeUnit unit) => apply('DateDiff', <Expr>[from, to, value(unit.wireValue)]);

  static Expr now() => apply('Now', const <Expr>[]);

  static Expr size(Expr arg) => apply('Size', <Expr>[arg]);

  static Expr typeOf(Expr arg) => apply('TypeOf', <Expr>[arg]);

  static Expr _many(String op, List<Expr> args) {
    if (args.length < 2 || args.length > 32) {
      throw ArgumentError.value(args, 'args', '$op takes 2 to 32 arguments.');
    }
    return apply(op, args);
  }

  static Expr _part(String op, Expr dateTime, String? zone) =>
      apply(op, <Expr>[dateTime, if (zone != null) value(zone)]);
}

final class ComputedField {
  ComputedField(this.as, this.expr) {
    if (!_namePattern.hasMatch(as)) {
      throw ArgumentError.value(as, 'as', 'A computed name starts with a lowercase letter, then letters, digits or underscores.');
    }
  }

  static final RegExp _namePattern = RegExp(r'^[a-z][A-Za-z0-9_]*$');

  final String as;
  final Expr expr;

  JsonMap toJson() => <String, Object?>{'as': as, 'expr': expr.toJson()};
}

final class SortEntry {
  SortEntry.field(String this.field, {this.direction = SortDirection.asc}) : expr = null;

  SortEntry.expr(Expr this.expr, {this.direction = SortDirection.asc}) : field = null;

  factory SortEntry.fromSpec(SortSpec spec) => SortEntry.field(spec.field, direction: spec.direction);

  final String? field;
  final Expr? expr;
  final SortDirection direction;

  JsonMap toJson() {
    final map = <String, Object?>{};
    final expression = expr;
    if (expression != null) {
      map['expr'] = expression.toJson();
    } else {
      map['field'] = field;
    }
    map['direction'] = direction.wireValue;
    return map;
  }
}
