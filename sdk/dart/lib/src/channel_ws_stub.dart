import 'channel_ws.dart';
import 'errors.dart';

const bool isWebChannelPlatform = false;

Future<PlatformChannelSocket> connectPlatformChannelSocket(
  String url,
  Map<String, String> headers, {
  List<String> protocols = const <String>[],
}) {
  throw TerraScaleError(
    kind: TerraScaleErrorKind.invalid,
    code: 'socket_unavailable',
    message: 'WebSocket channels are not supported on this platform.',
  );
}
