part of 'terrascale.dart';

final class SecretsGetResult {
  final String value;
  const SecretsGetResult({required this.value});
  factory SecretsGetResult.fromJson(Json data) => SecretsGetResult(
    value: data["value"] as String
  );
  Json toJson() => {"value": value};
}

SecretsGetResult secretsGet({required String name}) {
  final reply = hostCall("ts_secrets", "get", {"name": name});
  return SecretsGetResult.fromJson(reply.meta as Json);
}
