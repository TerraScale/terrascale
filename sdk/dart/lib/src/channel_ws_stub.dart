import 'channel_ws.dart';
import 'errors.dart';

Future<PlatformChannelSocket> connectPlatformChannelSocket(
  String url,
  Map<String, String> headers,
) {
  throw TerraScaleError(
    kind: TerraScaleErrorKind.invalid,
    code: 'socket_unavailable',
    message: 'WebSocket channels are not supported on this platform.',
  );
}
