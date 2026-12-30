package ts

type LogResult struct {
	Accepted  bool `json:"accepted"`
	Truncated bool `json:"truncated"`
}

type LogClient struct{}

var Log = LogClient{}

func (LogClient) Write(level, message string, fields map[string]any) (*LogResult, error) {
	meta := map[string]any{
		"level":   level,
		"message": message,
	}
	if len(fields) > 0 {
		meta["fields"] = fields
	}
	res, _, err := callHost[LogResult](ModuleLog, withOp("write", meta), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (l LogClient) Debug(message string, fields map[string]any) {
	_, _ = l.Write("debug", message, fields)
}

func (l LogClient) Info(message string, fields map[string]any) {
	_, _ = l.Write("info", message, fields)
}

func (l LogClient) Warn(message string, fields map[string]any) {
	_, _ = l.Write("warn", message, fields)
}

func (l LogClient) Error(message string, fields map[string]any) {
	_, _ = l.Write("error", message, fields)
}
