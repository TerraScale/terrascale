package ts

const (
	StopReasonIdle     = "idle"
	StopReasonAge      = "age"
	StopReasonMemory   = "memory"
	StopReasonDeploy   = "deploy"
	StopReasonShutdown = "shutdown"
	StopReasonEvicted  = "evicted"
)

type StartEvent struct {
	Instance *InstanceInfo `json:"instance,omitempty"`
	Tenant   *Tenant       `json:"tenant,omitempty"`
	Version  string        `json:"version"`
}

type StopEvent struct {
	Reason string `json:"reason"`
}

func HandleStart(fn func(*StartEvent) error) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev StartEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		if fn != nil {
			if err := fn(&ev); err != nil {
				return nil, nil, err
			}
		}
		return map[string]bool{"ok": true}, nil, nil
	})
}

func HandleStop(fn func(*StopEvent) error) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev StopEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		if fn != nil {
			if err := fn(&ev); err != nil {
				return nil, nil, err
			}
		}
		return map[string]bool{"ok": true}, nil, nil
	})
}
