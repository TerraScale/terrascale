package ts

import (
	"bytes"
	"encoding/json"
	"testing"
)

func TestLifecycleAndRequestInstance(t *testing.T) {
	inStart, err := EncodeFrame(FormatJSON, map[string]any{
		"instance": map[string]any{"id": "inst-1", "key": "tenant-a"},
		"tenant":   map[string]any{"id": "t1", "externalId": "acme"},
		"version":  "v2",
	}, nil)
	if err != nil {
		t.Fatalf("encode start: %v", err)
	}
	SetTestInput(inStart)
	var gotStart *StartEvent
	rc := HandleStart(func(ev *StartEvent) error {
		gotStart = ev
		return nil
	})
	if rc != 0 || gotStart == nil || gotStart.Instance == nil || gotStart.Instance.ID != "inst-1" || gotStart.Instance.Key != "tenant-a" || gotStart.Version != "v2" {
		t.Fatalf("HandleStart mismatch: rc=%d ev=%#v", rc, gotStart)
	}

	inReq, err := EncodeFrame(FormatJSON, map[string]any{
		"id":       "r1",
		"method":   "GET",
		"path":     "/stats",
		"instance": map[string]any{"id": "inst-1", "calls": 42, "startedAt": "2026-12-29T00:00:00Z", "key": "tenant-a"},
	}, nil)
	if err != nil {
		t.Fatalf("encode req: %v", err)
	}
	SetTestInput(inReq)
	var gotInst *InstanceInfo
	rc = DispatchHandle(func(req *Request) *Response {
		gotInst = req.Instance
		return JSON(200, req.Instance)
	})
	if rc != 0 || gotInst == nil || gotInst.ID != "inst-1" || gotInst.Calls != 42 || gotInst.Key != "tenant-a" {
		t.Fatalf("Request.Instance mismatch: rc=%d inst=%#v", rc, gotInst)
	}
	outBytes, _ := TestOutput()
	outFrame, err := ReadFrame(outBytes)
	if err != nil || !bytes.Contains(outFrame.Body, []byte(`"calls":42`)) {
		t.Fatalf("unexpected response body: %v %s", err, outFrame.Body)
	}

	inStop, err := EncodeFrame(FormatJSON, map[string]any{"reason": StopReasonDeploy}, nil)
	if err != nil {
		t.Fatalf("encode stop: %v", err)
	}
	SetTestInput(inStop)
	var gotReason string
	rc = HandleStop(func(ev *StopEvent) error {
		gotReason = ev.Reason
		return nil
	})
	if rc != 0 || gotReason != StopReasonDeploy {
		t.Fatalf("HandleStop mismatch: rc=%d reason=%q", rc, gotReason)
	}
	stopOut, _ := TestOutput()
	stopFrame, _ := ReadFrame(stopOut)
	var okMap map[string]bool
	if err := json.Unmarshal(stopFrame.Meta, &okMap); err != nil || !okMap["ok"] {
		t.Fatalf("unexpected stop meta: %v %s", err, stopFrame.Meta)
	}
}

func TestInstanceAcrossJobs(t *testing.T) {
	for _, format := range []byte{FormatJSON, FormatMessagePack} {
		for _, id := range []string{"first", "second", ""} {
			meta := map[string]any{"id": "job"}
			if id != "" {
				meta["instance"] = InstanceInfo{ID: id, Calls: 27}
			}
			frame, err := EncodeFrame(format, meta, nil)
			if err != nil {
				t.Fatal(err)
			}
			SetTestInput(frame)
			var got *InstanceInfo
			rc := HandleJob(func(ev *JobEvent[string]) error {
				got = ev.Instance
				return nil
			})
			if rc != 0 || (id == "" && got != nil) || (id != "" && (got == nil || got.ID != id || got.Calls != 27)) {
				t.Fatalf("format=%d id=%q rc=%d instance=%+v", format, id, rc, got)
			}
		}
	}
}
