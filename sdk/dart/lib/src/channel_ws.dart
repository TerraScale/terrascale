import 'dart:async';

abstract interface class PlatformChannelSocket {
  Stream<String> get messages;
  Future<String?> get closedReason;
  int? get closedCode;
  void send(String text);
  Future<void> close([int code = 1000, String reason = '']);
}
