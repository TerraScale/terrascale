part of 'terrascale.dart';

final _longDigits = RegExp(r'\d{16}');
final _tokens = RegExp(
  r'"(?:[^"\\]|\\.)*"|-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?',
);
final _integer = RegExp(r'^-?\d{16,}$');
final _random = Random();
int _sequence = 0;
String _marker() =>
    '@ts-int:' +
    _random.nextInt(1 << 30).toString() +
    ':' +
    (_sequence++).toString() +
    ':';

dynamic decodeJson(String text) {
  if (!_longDigits.hasMatch(text)) return jsonDecode(text);
  while (true) {
    final prefix = _marker();
    if (text.contains(prefix)) continue;
    var collision = false;
    var inserted = false;
    final marked = text.replaceAllMapped(_tokens, (m) {
      final token = m[0]!;
      if (token.startsWith('"') &&
          token.contains(r'\u') &&
          (jsonDecode(token) as String).startsWith(prefix))
        collision = true;
      if (!_integer.hasMatch(token) ||
          num.parse(token).abs() <= 9007199254740991)
        return token;
      inserted = true;
      return '"$prefix$token"';
    });
    if (collision) continue;
    if (!inserted) return jsonDecode(text);
    return jsonDecode(
      marked,
      reviver: (key, value) => value is String && value.startsWith(prefix)
          ? BigInt.parse(value.substring(prefix.length))
          : value,
    );
  }
}

String encodeJson(Object? value) {
  while (true) {
    String? prefix;
    var count = 0;
    final marked = jsonEncode(
      value,
      toEncodable: (dynamic item) {
        if (item is! BigInt) return item.toJson();
        count++;
        prefix ??= _marker();
        return '$prefix$item';
      },
    );
    if (prefix == null) return marked;
    final start = '"$prefix';
    final result = marked.replaceAllMapped(_tokens, (m) {
      final token = m[0]!;
      if (!token.startsWith(start)) return token;
      count--;
      return token.substring(start.length, token.length - 1);
    });
    if (count == 0) return result;
  }
}
