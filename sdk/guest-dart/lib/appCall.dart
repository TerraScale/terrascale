part of 'terrascale.dart';

final class AppCallCallResult {
  final Object? result;
  const AppCallCallResult({this.result});
  factory AppCallCallResult.fromJson(Json data) => AppCallCallResult(
    result: data["result"] == null ? null : data["result"] as Object
  );
  Json toJson() => {if (result != null) "result": result};
}

Binary<AppCallCallResult> appCallCall({required String app, required String export, Object? payload, Uint8List? body}) {
  final reply = hostCall("ts_app_call", "call", {"app": app, "export": export, if (payload != null) "payload": payload}, body);
  return Binary(AppCallCallResult.fromJson(reply.meta as Json), reply.body);
}

final class AppCallRegistryResultAppsItem {
  final String app;
  final String mount;
  final String version;
  final List<Json> menu;
  final List<Json> permissions;
  final List<Json> tools;
  final bool untrusted;
  const AppCallRegistryResultAppsItem({required this.app, required this.mount, required this.version, required this.menu, required this.permissions, required this.tools, required this.untrusted});
  factory AppCallRegistryResultAppsItem.fromJson(Json data) => AppCallRegistryResultAppsItem(
    app: data["app"] as String,
    mount: data["mount"] as String,
    version: data["version"] as String,
    menu: (data["menu"] as List).map((e) => e as Json).toList(),
    permissions: (data["permissions"] as List).map((e) => e as Json).toList(),
    tools: (data["tools"] as List).map((e) => e as Json).toList(),
    untrusted: data["untrusted"] as bool
  );
  Json toJson() => {"app": app, "mount": mount, "version": version, "menu": menu, "permissions": permissions, "tools": tools, "untrusted": untrusted};
}

final class AppCallRegistryResult {
  final List<AppCallRegistryResultAppsItem> apps;
  final bool untrusted;
  final String permissionsNote;
  final String trustNote;
  const AppCallRegistryResult({required this.apps, required this.untrusted, required this.permissionsNote, required this.trustNote});
  factory AppCallRegistryResult.fromJson(Json data) => AppCallRegistryResult(
    apps: (data["apps"] as List).map((e) => AppCallRegistryResultAppsItem.fromJson(e as Json)).toList(),
    untrusted: data["untrusted"] as bool,
    permissionsNote: data["permissionsNote"] as String,
    trustNote: data["trustNote"] as String
  );
  Json toJson() => {"apps": apps, "untrusted": untrusted, "permissionsNote": permissionsNote, "trustNote": trustNote};
}

AppCallRegistryResult appCallRegistry() {
  final reply = hostCall("ts_app_call", "registry", {});
  return AppCallRegistryResult.fromJson(reply.meta as Json);
}
