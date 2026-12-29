namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsRealtimeSnippets
{
    public const string LiveGo = """
        r.Get("/orders/live", func(req *ts.Request) *ts.Response {
            return ts.Live("render_orders").
                Watch("orders").
                Room("orders").
                Selector("#orders").
                HTML("<div id=\"orders\">Loading</div>").
                Response()
        })

        //go:wasmexport render_orders
        func renderOrders() int32 {
            return ts.HandleLive(func(ev *ts.LiveEvent) (*ts.LiveOutput, error) {
                page, err := ts.CollectionOf[Order]("orders").Query().Limit(20).Run()
                if err != nil {
                    return nil, err
                }
                return ts.NewLiveOutput().
                    Elements(renderOrdersHTML(page.Items), "#orders", "outer").
                    Signals(map[string]any{"count": len(page.Items)}), nil
            })
        }
        """;

    public const string LiveTypeScript = """
        app.get("/orders/live", (c) =>
          c.live({
            render: "render_orders",
            watch: [{ collection: "orders" }],
            room: "orders",
            selector: "#orders",
            html: "<div id=\"orders\">Loading</div>",
          }),
        );

        app.liveRender("render_orders", (_ev, env) => {
          const page = env.db.collection("orders").query({ limit: 20 });
          const count = page.ok ? page.data.items.length : 0;
          return {
            events: [
              { type: "elements", html: `<div id="orders">${count} orders</div>`, selector: "#orders", mode: "outer" },
              { type: "signals", signals: { count } },
            ],
          };
        });
        """;

    public const string LiveRust = """
        fn orders_live(_req: Request) -> Result<Response> {
            Live::new("render_orders")
                .watch_collection("orders")
                .room("orders")
                .selector("#orders")
                .html("<div id=\"orders\">Loading</div>")
                .into_response()
        }

        fn handle_render_orders(_input: RenderInput) -> Result<RenderOutput> {
            let page = db_main().collection::<Order>("orders").query(&QueryRequest::new().limit(20))?;
            RenderOutput::new()
                .elements(format!("<div id=\"orders\">{} orders</div>", page.items.len()), Some("#orders"), Some(LiveMode::Outer))
                .signals(&json!({ "count": page.items.len() }))
        }

        export_render!(render_orders, handle_render_orders);
        """;

    public const string ProxyGo = """
        r.Post("/api/chat", func(req *ts.Request) *ts.Response {
            return ts.Proxy("https://api.example.com/v1/chat/completions").
                Method("POST").
                Header("content-type", "application/json").
                SecretHeader("authorization", "Bearer {{AI_API_KEY}}").
                Transform("transform_token").
                IdleTimeoutMs(30000).
                Body(req.Body).
                Response()
        })

        //go:wasmexport transform_token
        func transformToken() int32 {
            return ts.HandleProxyTransform(func(ev *ts.ProxyEvent) (*ts.ProxyOutput, error) {
                if ev.Data == "[DONE]" {
                    return &ts.ProxyOutput{Done: true}, nil
                }
                return &ts.ProxyOutput{
                    Events: []ts.ProxyChunk{{Event: "token", Data: ev.Data}},
                }, nil
            })
        }
        """;

    public const string ProxyTypeScript = """
        app.post("/api/chat", (c) =>
          c.proxy(
            {
              url: "https://api.example.com/v1/chat/completions",
              method: "POST",
              headers: { "content-type": "application/json" },
              secretHeaders: { authorization: "Bearer {{AI_API_KEY}}" },
              transform: "transform_token",
              idleTimeoutMs: 30_000,
            },
            c.req.bytes(),
          ),
        );

        app.proxyTransform("transform_token", (ev) => {
          if (ev.data === "[DONE]") return { events: [], done: true };
          return { events: [{ event: "token", data: ev.data }] };
        });
        """;

    public const string ProxyRust = """
        fn chat(req: Request) -> Result<Response> {
            Proxy::new("https://api.example.com/v1/chat/completions")
                .method("POST")
                .header("content-type", "application/json")
                .secret_header("authorization", "Bearer {{AI_API_KEY}}")
                .transform("transform_token")
                .idle_timeout_ms(30_000)
                .body(req.body)
                .into_response()
        }

        fn handle_transform_token(input: ProxyInput) -> Result<ProxyOutput> {
            let data = input.data.unwrap_or_default();
            if data == "[DONE]" {
                return Ok(ProxyOutput::new().done(true));
            }
            Ok(ProxyOutput::new().event(ProxyEvent::named("token", data)))
        }

        export_proxy_transform!(transform_token, handle_transform_token);
        """;

    public const string SocketGo = """
        //go:wasmexport on_ws_connect
        func onWsConnect() int32 {
            return ts.HandleSocketConnect(func(req *ts.Request) *ts.Response {
                return ts.Socket().Room("chat:general").Response()
            })
        }

        //go:wasmexport on_ws_message
        func onWsMessage() int32 {
            return ts.HandleSocketMessage(func(msg *ts.SocketMessage) (*ts.SocketOutput, error) {
                return ts.NewSocketOutput().Broadcast("chat:general", msg.Text(), true), nil
            })
        }

        //go:wasmexport on_ws_close
        func onWsClose() int32 {
            return ts.HandleSocketClose(func(_ *ts.SocketClose) (*ts.SocketOutput, error) {
                return ts.NewSocketOutput(), nil
            })
        }
        """;

    public const string SocketTypeScript = """
        import { socketActions } from "@terrascale/guest";

        app.socket({
          connect: (c) => c.socket({ room: ["chat:general"] }),
          message: (_input, body) => ({
            actions: [
              socketActions.broadcast("chat:general", new TextDecoder().decode(body), true),
            ],
          }),
          close: () => ({ actions: [] }),
        });
        """;

    public const string SocketRust = """
        fn handle_ws_connect(_req: Request) -> Result<Response> {
            Socket::new().room("chat:general").into_response()
        }

        fn handle_ws_message(input: WsMessageInput) -> Result<SocketOutput> {
            let text = String::from_utf8_lossy(&input.body).into_owned();
            Ok(SocketOutput::new().broadcast_text("chat:general", text, true))
        }

        fn handle_ws_close(_input: WsCloseInput) -> Result<SocketOutput> {
            Ok(SocketOutput::new())
        }

        export_ws_connect!(handle_ws_connect);
        export_ws_message!(handle_ws_message);
        export_ws_close!(handle_ws_close);
        """;

    public const string PublishGo = """
        _, err := ts.Realtime.Publish("orders", "updated", map[string]any{"orderId": orderID})
        if err != nil {
            return ts.ErrorResponse(err)
        }
        """;

    public const string PublishTypeScript = """
        c.env.realtime.publish("orders", "updated", { orderId });
        """;

    public const string PublishRust = """
        realtime().publish("orders", "updated", Some(&json!({ "orderId": order_id })), &[])?;
        """;
}
