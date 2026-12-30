using System.Text.Json;

namespace TerraScale.Guest;

public static partial class AppRuntime
{
    private static readonly byte[] EmptyObjectFrame = AbiFrame.Encode("{}"u8);
    static AppRuntime() => Console.SetOut(new GuestLogWriter());

    public static int RunHandle(Router router) =>
        RunHandle(router.Dispatch);

    public static int RunHandle(Func<AppRequest, AppResponse> handler) =>
        RunGuarded(frame =>
        {
            var request = AppRequest.FromMeta(frame.Meta, frame.Body);
            var response = handler(request);
            GuestAbi.WriteOutput(response.EncodeFrame());
            return 0;
        });

    public static int RunBeforeUpload(Func<AppRequest, AppResponse> handler) =>
        RunHandle(handler);

    public static int RunSocketConnect(Func<AppRequest, AppResponse> handler) =>
        RunHandle(handler);

    public static int RunLiveRender(Func<LiveRenderRequest, LiveRenderResponse> handler) =>
        RunGuarded(frame =>
        {
            var request = LiveRenderRequest.FromMeta(frame.Meta);
            var response = handler(request);
            GuestAbi.WriteOutput(response.EncodeFrame());
            return 0;
        });

    public static int RunProxyTransform(Func<ProxyTransformRequest, ProxyTransformResponse> handler) =>
        RunGuarded(frame =>
        {
            var request = ProxyTransformRequest.FromMeta(frame.Meta);
            var response = handler(request);
            GuestAbi.WriteOutput(response.EncodeFrame());
            return 0;
        });

    public static int RunSocketMessage(Func<SocketMessageRequest, SocketResponse> handler) =>
        RunGuarded(frame =>
        {
            var request = SocketMessageRequest.FromMeta(frame.Meta, frame.Body);
            var response = handler(request);
            GuestAbi.WriteOutput(response.EncodeFrame());
            return 0;
        });

    public static int RunSocketClose(Func<SocketCloseRequest, SocketResponse> handler) =>
        RunGuarded(frame =>
        {
            var request = SocketCloseRequest.FromMeta(frame.Meta);
            var response = handler(request);
            GuestAbi.WriteOutput(response.EncodeFrame());
            return 0;
        });

    public static int RunCron(Func<CronEvent, BackgroundOutcome> handler) =>
        RunGuarded(frame =>
        {
            var ev = CronEvent.FromMeta(frame.Meta);
            return handler(ev) switch
            {
                BackgroundOk => WriteOkFrame(),
                BackgroundFailure failure => GuestAbi.Fail(failure.Message),
            };
        });

    public static int RunQueue(Func<QueueMessageEvent, BackgroundOutcome> handler) =>
        RunGuarded(frame =>
        {
            var ev = QueueMessageEvent.FromMeta(frame.Meta);
            return handler(ev) switch
            {
                BackgroundOk => WriteOkFrame(),
                BackgroundFailure failure => GuestAbi.Fail(failure.Message),
            };
        });

    public static int RunJob(Func<JsonElement, BackgroundOutcome> handler) =>
        RunGuarded(frame => handler(frame.Meta) switch
        {
            BackgroundOk => WriteOkFrame(),
            BackgroundFailure failure => GuestAbi.Fail(failure.Message),
        });

    private static int WriteOkFrame()
    {
        GuestAbi.WriteOutput(EmptyObjectFrame);
        return 0;
    }

    private static int RunGuarded(Func<DecodedFrame, int> run)
    {
        try
        {
            var input = GuestAbi.ReadInput();
            return AbiFrame.Decode(input) switch
            {
                DecodedFrame frame => Dispatch(frame, run),
                FrameError error => GuestAbi.Fail(error.Message),
            };
        }
        catch (Exception ex)
        {
            Telemetry.Capture(ex);
            return GuestAbi.Fail("Unhandled guest exception.");
        }
    }
}
