package ts

import "encoding/json"

type LiveWatch struct {
	Database   string `json:"database,omitempty"`
	Collection string `json:"collection"`
	Where      any    `json:"where,omitempty"`
}

type LiveDirective struct {
	Kind     string      `json:"kind"`
	Watch    []LiveWatch `json:"watch,omitempty"`
	Room     string      `json:"room,omitempty"`
	Render   string      `json:"render"`
	State    any         `json:"state,omitempty"`
	Share    string      `json:"share,omitempty"`
	Signals  any         `json:"signals,omitempty"`
	HTML     string      `json:"html,omitempty"`
	Selector string      `json:"selector,omitempty"`
}

type LiveBuilder struct {
	d LiveDirective
}

func Live(render string) *LiveBuilder {
	return &LiveBuilder{d: LiveDirective{Kind: "live", Render: render}}
}

func (b *LiveBuilder) Watch(collection string, where ...Filter) *LiveBuilder {
	var w any
	if len(where) == 1 {
		w = where[0]
	} else if len(where) > 1 {
		w = And(where...)
	}
	b.d.Watch = append(b.d.Watch, LiveWatch{Collection: collection, Where: w})
	return b
}

func (b *LiveBuilder) WatchDB(database, collection string, where ...Filter) *LiveBuilder {
	var w any
	if len(where) == 1 {
		w = where[0]
	} else if len(where) > 1 {
		w = And(where...)
	}
	b.d.Watch = append(b.d.Watch, LiveWatch{Database: database, Collection: collection, Where: w})
	return b
}

func (b *LiveBuilder) Room(room string) *LiveBuilder {
	b.d.Room = room
	return b
}

func (b *LiveBuilder) State(state any) *LiveBuilder {
	b.d.State = state
	return b
}

func (b *LiveBuilder) Share(key string) *LiveBuilder {
	b.d.Share = key
	return b
}

func (b *LiveBuilder) Signals(signals any) *LiveBuilder {
	b.d.Signals = signals
	return b
}

func (b *LiveBuilder) HTML(html string) *LiveBuilder {
	b.d.HTML = html
	return b
}

func (b *LiveBuilder) Selector(selector string) *LiveBuilder {
	b.d.Selector = selector
	return b
}

func (b *LiveBuilder) Directive() LiveDirective {
	return b.d
}

func (b *LiveBuilder) Response() *Response {
	return &Response{Status: 200, Directive: b.d}
}

type LiveChange struct {
	Database   string `json:"database"`
	Collection string `json:"collection"`
	ID         string `json:"id"`
	Op         string `json:"op"`
}

type LiveMessage struct {
	Event string          `json:"event"`
	Data  json.RawMessage `json:"data,omitempty"`
}

type LiveEvent struct {
	Room     string          `json:"room,omitempty"`
	Instance *InstanceInfo   `json:"instance,omitempty"`
	Event    string          `json:"event"`
	Changes  []LiveChange    `json:"changes,omitempty"`
	Message  *LiveMessage    `json:"message,omitempty"`
	State    json.RawMessage `json:"state,omitempty"`
	User     *User           `json:"user,omitempty"`
	Tenant   *Tenant         `json:"tenant,omitempty"`
	Path     string          `json:"path,omitempty"`
	Query    string          `json:"query,omitempty"`
	Version  string          `json:"version,omitempty"`
}

func (e *LiveEvent) DecodeState(dst any) error {
	if e == nil || len(e.State) == 0 || string(e.State) == "null" {
		return nil
	}
	return json.Unmarshal(e.State, dst)
}

type LiveAction struct {
	Type     string `json:"type"`
	HTML     string `json:"html,omitempty"`
	Selector string `json:"selector,omitempty"`
	Mode     string `json:"mode,omitempty"`
	Signals  any    `json:"signals,omitempty"`
	Name     string `json:"name,omitempty"`
	Data     any    `json:"data,omitempty"`
	URL      string `json:"url,omitempty"`
}

type LiveOutput struct {
	Events []LiveAction `json:"events"`
	State  any          `json:"state,omitempty"`
}

func NewLiveOutput() *LiveOutput {
	return &LiveOutput{Events: []LiveAction{}}
}

func (o *LiveOutput) Elements(html, selector, mode string) *LiveOutput {
	o.Events = append(o.Events, LiveAction{Type: "elements", HTML: html, Selector: selector, Mode: mode})
	return o
}

func (o *LiveOutput) Signals(signals any) *LiveOutput {
	o.Events = append(o.Events, LiveAction{Type: "signals", Signals: signals})
	return o
}

func (o *LiveOutput) Event(name string, data any) *LiveOutput {
	o.Events = append(o.Events, LiveAction{Type: "event", Name: name, Data: data})
	return o
}

func (o *LiveOutput) Redirect(url string) *LiveOutput {
	o.Events = append(o.Events, LiveAction{Type: "redirect", URL: url})
	return o
}

func (o *LiveOutput) Close() *LiveOutput {
	o.Events = append(o.Events, LiveAction{Type: "close"})
	return o
}

func (o *LiveOutput) WithState(state any) *LiveOutput {
	o.State = state
	return o
}

type ProxyDirective struct {
	Kind          string   `json:"kind"`
	URL           string   `json:"url"`
	Method        string   `json:"method,omitempty"`
	Headers       []Header `json:"headers,omitempty"`
	SecretHeaders []Header `json:"secretHeaders,omitempty"`
	Transform     string   `json:"transform,omitempty"`
	IdleTimeoutMs int      `json:"idleTimeoutMs,omitempty"`
}

type ProxyBuilder struct {
	d    ProxyDirective
	body []byte
}

func Proxy(url string) *ProxyBuilder {
	return &ProxyBuilder{d: ProxyDirective{Kind: "proxy", URL: url}}
}

func (b *ProxyBuilder) Method(method string) *ProxyBuilder {
	b.d.Method = method
	return b
}

func (b *ProxyBuilder) Header(name, value string) *ProxyBuilder {
	b.d.Headers = append(b.d.Headers, Header{name, value})
	return b
}

func (b *ProxyBuilder) SecretHeader(name, template string) *ProxyBuilder {
	b.d.SecretHeaders = append(b.d.SecretHeaders, Header{name, template})
	return b
}

func (b *ProxyBuilder) Transform(export string) *ProxyBuilder {
	b.d.Transform = export
	return b
}

func (b *ProxyBuilder) IdleTimeoutMs(ms int) *ProxyBuilder {
	b.d.IdleTimeoutMs = ms
	return b
}

func (b *ProxyBuilder) Body(body []byte) *ProxyBuilder {
	b.body = body
	return b
}

func (b *ProxyBuilder) Directive() ProxyDirective {
	return b.d
}

func (b *ProxyBuilder) Response() *Response {
	return &Response{Status: 200, Directive: b.d, Body: b.body}
}

type ProxyEvent struct {
	Instance *InstanceInfo   `json:"instance,omitempty"`
	Event    string          `json:"event"`
	Data     string          `json:"data"`
	Index    int             `json:"index"`
	State    json.RawMessage `json:"state,omitempty"`
}

type ProxyChunk struct {
	Event string `json:"event,omitempty"`
	Data  string `json:"data"`
}

type ProxyOutput struct {
	Events []ProxyChunk `json:"events"`
	State  any          `json:"state,omitempty"`
	Done   bool         `json:"done,omitempty"`
}

type SocketDirective struct {
	Kind        string   `json:"kind"`
	Room        []string `json:"room,omitempty"`
	State       any      `json:"state,omitempty"`
	Subprotocol string   `json:"subprotocol,omitempty"`
}

type SocketBuilder struct {
	d SocketDirective
}

func Socket() *SocketBuilder {
	return &SocketBuilder{d: SocketDirective{Kind: "socket"}}
}

func (b *SocketBuilder) Room(rooms ...string) *SocketBuilder {
	b.d.Room = append(b.d.Room, rooms...)
	return b
}

func (b *SocketBuilder) State(state any) *SocketBuilder {
	b.d.State = state
	return b
}

func (b *SocketBuilder) Subprotocol(proto string) *SocketBuilder {
	b.d.Subprotocol = proto
	return b
}

func (b *SocketBuilder) Directive() SocketDirective {
	return b.d
}

func (b *SocketBuilder) Response() *Response {
	return &Response{Status: 200, Directive: b.d}
}

type SocketMessage struct {
	Instance   *InstanceInfo   `json:"instance,omitempty"`
	Connection string          `json:"connection"`
	Rooms      []string        `json:"rooms"`
	State      json.RawMessage `json:"state,omitempty"`
	User       *User           `json:"user,omitempty"`
	Tenant     *Tenant         `json:"tenant,omitempty"`
	Binary     bool            `json:"binary"`
	Body       []byte          `json:"-"`
}

func (m *SocketMessage) DecodeState(dst any) error {
	if m == nil || len(m.State) == 0 || string(m.State) == "null" {
		return nil
	}
	return json.Unmarshal(m.State, dst)
}

func (m *SocketMessage) Text() string {
	if m == nil {
		return ""
	}
	return string(m.Body)
}

type SocketClose struct {
	Instance   *InstanceInfo   `json:"instance,omitempty"`
	Connection string          `json:"connection"`
	Rooms      []string        `json:"rooms"`
	State      json.RawMessage `json:"state,omitempty"`
	Code       int             `json:"code"`
}

func (c *SocketClose) DecodeState(dst any) error {
	if c == nil || len(c.State) == 0 || string(c.State) == "null" {
		return nil
	}
	return json.Unmarshal(c.State, dst)
}

type SocketAction struct {
	Type       string `json:"type"`
	Connection string `json:"connection,omitempty"`
	Room       string `json:"room,omitempty"`
	ExceptSelf bool   `json:"exceptSelf,omitempty"`
	Data       string `json:"data,omitempty"`
	DataIndex  *int   `json:"dataIndex,omitempty"`
	Code       int    `json:"code,omitempty"`
	Reason     string `json:"reason,omitempty"`
}

type SocketOutput struct {
	Actions []SocketAction `json:"actions"`
	State   any            `json:"state,omitempty"`
	Parts   []int          `json:"parts,omitempty"`
	body    []byte
}

func NewSocketOutput() *SocketOutput {
	return &SocketOutput{Actions: []SocketAction{}}
}

func (o *SocketOutput) Send(connection, data string) *SocketOutput {
	o.Actions = append(o.Actions, SocketAction{Type: "send", Connection: connection, Data: data})
	return o
}

func (o *SocketOutput) SendBinary(connection string, data []byte) *SocketOutput {
	idx := len(o.Parts)
	o.Parts = append(o.Parts, len(data))
	o.body = append(o.body, data...)
	o.Actions = append(o.Actions, SocketAction{Type: "send", Connection: connection, DataIndex: &idx})
	return o
}

func (o *SocketOutput) Broadcast(room, data string, exceptSelf bool) *SocketOutput {
	o.Actions = append(o.Actions, SocketAction{Type: "broadcast", Room: room, ExceptSelf: exceptSelf, Data: data})
	return o
}

func (o *SocketOutput) BroadcastBinary(room string, data []byte, exceptSelf bool) *SocketOutput {
	idx := len(o.Parts)
	o.Parts = append(o.Parts, len(data))
	o.body = append(o.body, data...)
	o.Actions = append(o.Actions, SocketAction{Type: "broadcast", Room: room, ExceptSelf: exceptSelf, DataIndex: &idx})
	return o
}

func (o *SocketOutput) Join(room string) *SocketOutput {
	o.Actions = append(o.Actions, SocketAction{Type: "join", Room: room})
	return o
}

func (o *SocketOutput) Leave(room string) *SocketOutput {
	o.Actions = append(o.Actions, SocketAction{Type: "leave", Room: room})
	return o
}

func (o *SocketOutput) Close(code int, reason string) *SocketOutput {
	o.Actions = append(o.Actions, SocketAction{Type: "close", Code: code, Reason: reason})
	return o
}

func (o *SocketOutput) WithState(state any) *SocketOutput {
	o.State = state
	return o
}

func (m *SocketMessage) JSON(dst any) error {
	if m == nil || m.Binary {
		return &Error{Code: CodeInvalidRequest, Message: "expected a text message"}
	}
	if err := json.Unmarshal(m.Body, dst); err != nil {
		return &Error{Code: CodeInvalidRequest, Message: err.Error()}
	}
	return nil
}

func (o *SocketOutput) SendJSON(connection string, value any) (*SocketOutput, error) {
	data, err := json.Marshal(value)
	if err != nil {
		return nil, err
	}
	return o.Send(connection, string(data)), nil
}

func (o *SocketOutput) BroadcastJSON(room string, value any, exceptSelf bool) (*SocketOutput, error) {
	data, err := json.Marshal(value)
	if err != nil {
		return nil, err
	}
	return o.Broadcast(room, string(data), exceptSelf), nil
}
