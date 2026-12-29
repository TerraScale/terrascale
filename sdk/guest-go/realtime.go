package ts

type PublishResult struct {
	Delivered string `json:"delivered"`
}

type RealtimeClient struct{}

var Realtime = RealtimeClient{}

func (RealtimeClient) Publish(room, event string, data any) (*PublishResult, error) {
	return Realtime.PublishBytes(room, event, data, nil)
}

func (RealtimeClient) PublishBytes(room, event string, data any, body []byte) (*PublishResult, error) {
	fields := map[string]any{
		"room":  room,
		"event": event,
	}
	if data != nil {
		fields["data"] = data
	}
	res, _, err := callHost[PublishResult](ModuleRealtime, withOp("publish", fields), body)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

type PurgeResult struct {
	Delivered string `json:"delivered"`
	Purged    int    `json:"purged"`
}

func (RealtimeClient) PurgeCache(tags, paths []string) (PurgeResult, error) {
	res, _, err := callHost[PurgeResult](ModuleRealtime, withOp("purgeCache", map[string]any{"tags": tags, "paths": paths}), nil)
	return res, err
}
