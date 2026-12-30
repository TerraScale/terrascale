package main

import (
	"fmt"
	"html/template"
	"net/http"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
	"github.com/TerraScale/terrascale/sdk/guest-go/apps"
	"github.com/TerraScale/terrascale/sdk/guest-go/nethttp"
	"github.com/TerraScale/terrascale/sdk/guest-go/page"
)

type Product struct {
	Name  string `json:"name"`
	Price int    `json:"price"`
	SKU   string `json:"sku"`
}

type OrderEvent struct {
	OrderID   string `json:"orderId"`
	ProductID string `json:"productId"`
	Qty       int    `json:"qty"`
}

type SocketState struct {
	Nickname string `json:"nickname"`
	Count    int    `json:"count"`
}

var (
	products = ts.CollectionOf[Product]("products")
	bucket   = ts.Files("files")
	router   = buildRouter()
	pageTmpl = template.Must(template.New("page").Parse(
		`<!doctype html><html><head><link rel="stylesheet" href="{{.CSS}}"></head><body><h1>TerraScale Shop</h1><div id="products">{{template "list" .Items}}</div></body></html>`,
	))
	listTmpl = template.Must(pageTmpl.New("list").Parse(
		`<ul>{{range .}}<li><strong>{{.Data.Name}}</strong> ({{.Data.SKU}}) - {{.Data.Price}} cents</li>{{else}}<li>No products</li>{{end}}</ul>`,
	))
)

func buildRouter() *ts.Router {
	r := ts.NewRouter()
	r.Use(func(next ts.HandlerFunc) ts.HandlerFunc {
		return func(req *ts.Request) *ts.Response {
			resp := next(req)
			if resp != nil {
				resp.SetHeader("x-app", "shop")
			}
			return resp
		}
	})

	r.Get("/", func(req *ts.Request) *ts.Response {
		prodPage, err := products.Query().Sort("name", ts.Asc).Limit(50).Run()
		if err != nil {
			return ts.ErrorResponse(err)
		}
		fmt.Println("shop: rendering catalog", len(prodPage.Items))
		css := req.SharedAsset("theme", "shop.css")
		if css == "" {
			css = "/assets/shop.css"
		}
		return page.ExecuteTemplate(200, pageTmpl, "page", map[string]any{
			"CSS":   css,
			"Items": prodPage.Items,
		})
	})

	r.Get("/apps", func(req *ts.Request) *ts.Response {
		reg, err := apps.Registry()
		if err != nil {
			return ts.ErrorResponse(err)
		}
		return ts.JSON(200, reg)
	})

	r.Get("/products/{id}", func(req *ts.Request) *ts.Response {
		doc, err := products.Get(req.PathValue("id"), nil)
		if err != nil {
			return ts.ErrorResponse(err)
		}
		if doc == nil {
			return ts.JSONError(404, ts.CodeNotFound, "product not found")
		}
		return ts.JSON(200, doc)
	})

	r.Post("/products", func(req *ts.Request) *ts.Response {
		var p Product
		if err := req.JSON(&p); err != nil {
			return ts.ErrorResponse(err)
		}
		if p.Name == "" || p.Price < 0 {
			return ts.JSONError(400, ts.CodeInvalidRequest, "name and non-negative price are required")
		}
		doc, err := products.Insert(p)
		if err != nil {
			return ts.ErrorResponse(err)
		}
		_, _ = ts.Realtime.Publish("shop", "product_created", map[string]string{"id": doc.ID, "name": doc.Data.Name})
		return ts.JSON(201, doc)
	})

	r.Put("/files/{name...}", func(req *ts.Request) *ts.Response {
		key := req.PathValue("name")
		ct := req.HeaderGet("content-type")
		if ct == "" {
			ct = "application/octet-stream"
		}
		obj, err := bucket.Put(key, req.Body, ct)
		if err != nil {
			return ts.ErrorResponse(err)
		}
		return ts.JSON(201, obj)
	})

	r.Get("/files/{name...}", func(req *ts.Request) *ts.Response {
		obj, data, err := bucket.Get(req.PathValue("name"))
		if err != nil {
			return ts.ErrorResponse(err)
		}
		return ts.Bytes(200, obj.ContentType, data)
	})

	r.Get("/config", func(req *ts.Request) *ts.Response {
		val, err := ts.Secrets.Get("shop_api_key")
		if err != nil {
			return ts.ErrorResponse(err)
		}
		sess, err := ts.Auth.Session()
		if err != nil {
			return ts.ErrorResponse(err)
		}
		return ts.JSON(200, map[string]any{
			"secretConfigured": val != "",
			"secretLength":     len(val),
			"user":             sess.User,
			"tenant":           sess.Tenant,
		})
	})

	r.Get("/live", func(req *ts.Request) *ts.Response {
		prodPage, err := products.Query().Sort("name", ts.Asc).Limit(50).Run()
		if err != nil {
			return ts.ErrorResponse(err)
		}
		fmt.Println("shop: rendering catalog", len(prodPage.Items))
		html, err := page.Render(listTmpl, "list", prodPage.Items)
		if err != nil {
			return ts.ErrorResponse(err)
		}
		return ts.Live("render_live").
			Watch("products").
			Room("shop").
			HTML(html).
			Selector("#products").
			Signals(map[string]any{"count": len(prodPage.Items)}).
			Response()
	})

	r.Get("/proxy", func(req *ts.Request) *ts.Response {
		return ts.Proxy("https://api.example.com/status").
			Method("GET").
			SecretHeader("authorization", "Bearer {{shop_api_key}}").
			Response()
	})

	r.Get("/std/{name}", nethttp.Handler(http.HandlerFunc(func(w http.ResponseWriter, rq *http.Request) {
		http.SetCookie(w, &http.Cookie{Name: "visited", Value: rq.PathValue("name"), Path: "/", HttpOnly: true})
		w.Header().Set("content-type", "text/plain; charset=utf-8")
		w.WriteHeader(200)
		_, _ = fmt.Fprintf(w, "hello %s", rq.PathValue("name"))
	})))

	r.Get("/panic", func(req *ts.Request) *ts.Response {
		panic("boom")
	})

	return r
}

//go:wasmexport handle
func handle() int32 {
	return ts.HandleRequest(router)
}

//go:wasmexport render_live
func renderLive() int32 {
	return ts.HandleLive(func(ev *ts.LiveEvent) (*ts.LiveOutput, error) {
		prodPage, err := products.Query().Sort("name", ts.Asc).Limit(50).Run()
		if err != nil {
			return nil, err
		}
		html, err := page.Render(listTmpl, "list", prodPage.Items)
		if err != nil {
			return nil, err
		}
		return ts.NewLiveOutput().
			Elements(html, "#products", "inner").
			Signals(map[string]any{"count": len(prodPage.Items), "event": ev.Event}), nil
	})
}

//go:wasmexport on_ws_connect
func onWSConnect() int32 {
	return ts.HandleSocketConnect(func(req *ts.Request) *ts.Response {
		nick := req.QueryParam("nick")
		if nick == "" {
			nick = "guest"
		}
		return ts.Socket().
			Room("shop").
			State(SocketState{Nickname: nick, Count: 0}).
			Response()
	})
}

//go:wasmexport on_ws_message
func onWSMessage() int32 {
	return ts.HandleSocketMessage(func(msg *ts.SocketMessage) (*ts.SocketOutput, error) {
		var st SocketState
		if err := msg.DecodeState(&st); err != nil {
			return nil, err
		}
		st.Count++
		if msg.Binary {
			return ts.NewSocketOutput().
				SendBinary(msg.Connection, msg.Body).
				WithState(st), nil
		}
		return ts.NewSocketOutput().
			Broadcast("shop", fmt.Sprintf("%s: %s", st.Nickname, msg.Text()), false).
			WithState(st), nil
	})
}

//go:wasmexport on_ws_close
func onWSClose() int32 {
	return ts.HandleSocketClose(func(ev *ts.SocketClose) (*ts.SocketOutput, error) {
		ts.Log.Info("socket closed", map[string]any{"connection": ev.Connection, "code": ev.Code})
		return ts.NewSocketOutput(), nil
	})
}

//go:wasmexport on_cron
func onCron() int32 {
	return ts.HandleCron(func(ev *ts.CronEvent) error {
		page, err := products.Query().Limit(100).IncludeTotal(true).Run()
		if err != nil {
			return err
		}
		count := len(page.Items)
		if page.Total != nil {
			count = int(*page.Total)
		}
		ts.Log.Info("cron summary", map[string]any{"name": ev.Name, "products": count})
		_, err = ts.Realtime.Publish("shop", "summary", map[string]any{"products": count, "scheduledAt": ev.ScheduledAt})
		return err
	})
}

//go:wasmexport on_queue_message
func onQueueMessage() int32 {
	return ts.HandleQueue(func(ev *ts.QueueEvent[OrderEvent]) error {
		ts.Log.Info("order received", map[string]any{"id": ev.ID, "orderId": ev.Payload.OrderID, "qty": ev.Payload.Qty})
		return nil
	})
}

//go:wasmexport payment_quote
func paymentQuote() int32 {
	return ts.HandlePaymentQuote(func(req *ts.PaymentQuoteRequest) (*ts.PaymentQuote, error) {
		doc, err := products.Get(req.Reference, nil)
		if err != nil {
			return nil, err
		}
		if doc == nil {
			return nil, &ts.Error{Code: ts.CodeNotFound, Message: "product not found"}
		}
		return &ts.PaymentQuote{
			Reference: req.Reference,
			Amount:    doc.Data.Price,
			Currency:  "usd",
			Title:     doc.Data.Name,
			Language:  "en",
		}, nil
	})
}

//go:wasmexport payment_confirm
func paymentConfirm() int32 {
	return ts.HandlePaymentConfirm(func(ev *ts.PaymentConfirmEvent) (*ts.PaymentConfirmResult, error) {
		if ev.Amount <= 0 || ev.Receipt == "" {
			return &ts.PaymentConfirmResult{Accepted: false, Reason: "invalid payment"}, nil
		}
		ts.Log.Info("payment confirmed", map[string]any{"reference": ev.Reference, "receipt": ev.Receipt, "amount": ev.Amount})
		return &ts.PaymentConfirmResult{Accepted: true}, nil
	})
}

//go:wasmexport before_upload
func beforeUpload() int32 {
	return ts.HandleUploadAuth(func(req *ts.Request) *ts.Response {
		if !req.IsAuthenticated() {
			return ts.JSONError(403, ts.CodeForbidden, "sign in required")
		}
		return ts.NewResponse(200)
	})
}

//go:wasmexport describe_manifest
func describeManifest() int32 {
	return ts.HandleDescribe(func() (*ts.DescribeBuilder, error) {
		return ts.Describe().
			Menu(ts.MenuItem{
				ID:         "catalog",
				Path:       "/",
				Icon:       "store",
				Order:      10,
				Label:      ts.TextI18n("Catalogo", "Catalog"),
				Permission: "shop.read",
			}).
			Permission("shop.read", "Ver produtos", "View products").
			Permission("shop.write", "Editar produtos", "Edit products").
			Tool(ts.ToolDef{
				Name:        "lookup_product",
				Export:      "tool_lookup_product",
				Description: ts.TextI18n("Busca um produto por ID", "Look up a product by ID"),
				Permission:  "shop.read",
				Input: map[string]any{
					"type": "object",
					"properties": map[string]any{
						"id": map[string]any{"type": "string"},
					},
					"required": []string{"id"},
				},
			}), nil
	})
}

type LookupInput struct {
	ID string `json:"id"`
}

//go:wasmexport tool_lookup_product
func toolLookupProduct() int32 {
	return ts.HandleTool(func(in *ts.AppCallInput[LookupInput]) (*ts.Doc[Product], error) {
		if in.Payload.ID == "" {
			return nil, &ts.Error{Code: ts.CodeInvalidRequest, Message: "id is required"}
		}
		return products.Get(in.Payload.ID, nil)
	})
}

func main() {}
