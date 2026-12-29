part of 'terrascale.dart';

final class AuthSessionResultUser {
  final String id;
  final String? email;
  const AuthSessionResultUser({required this.id, this.email});
  factory AuthSessionResultUser.fromJson(Json data) => AuthSessionResultUser(
    id: data["id"] as String,
    email: data["email"] == null ? null : data["email"] as String
  );
  Json toJson() => {"id": id, if (email != null) "email": email};
}

final class AuthSessionResultTenant {
  final String id;
  final String externalId;
  final String? slug;
  const AuthSessionResultTenant({required this.id, required this.externalId, this.slug});
  factory AuthSessionResultTenant.fromJson(Json data) => AuthSessionResultTenant(
    id: data["id"] as String,
    externalId: data["externalId"] as String,
    slug: data["slug"] == null ? null : data["slug"] as String
  );
  Json toJson() => {"id": id, "externalId": externalId, if (slug != null) "slug": slug};
}

final class AuthSessionResult {
  final AuthSessionResultUser? user;
  final AuthSessionResultTenant? tenant;
  const AuthSessionResult({this.user, this.tenant});
  factory AuthSessionResult.fromJson(Json data) => AuthSessionResult(
    user: data["user"] == null ? null : AuthSessionResultUser.fromJson(data["user"] as Json),
    tenant: data["tenant"] == null ? null : AuthSessionResultTenant.fromJson(data["tenant"] as Json)
  );
  Json toJson() => {if (user != null) "user": user, if (tenant != null) "tenant": tenant};
}

AuthSessionResult authSession() {
  final reply = hostCall("ts_auth", "session", {});
  return AuthSessionResult.fromJson(reply.meta as Json);
}

final class AuthFeatureResult {
  final bool enabled;
  const AuthFeatureResult({required this.enabled});
  factory AuthFeatureResult.fromJson(Json data) => AuthFeatureResult(
    enabled: data["enabled"] as bool
  );
  Json toJson() => {"enabled": enabled};
}

AuthFeatureResult authFeature({required String key}) {
  final reply = hostCall("ts_auth", "feature", {"key": key});
  return AuthFeatureResult.fromJson(reply.meta as Json);
}
