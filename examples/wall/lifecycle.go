package main

import (
	"strings"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

type Maintenance struct {
	Ran     int64
	Deleted int
}

var records = ts.CollectionOf[Maintenance]("maintenance")

const maintenanceID = "00000000000000000000000002"

func readMaintenance(result *Report) error {
	doc, err := records.Get(maintenanceID, nil)
	if err != nil && !ts.IsNotFound(err) {
		return err
	}
	if doc == nil {
		result.Results["Cron"] = "Waiting for the first minute"
	} else {
		result.Results["Cron"] = time.UnixMilli(doc.Data.Ran).UTC().Format("15:04:05 UTC") + " · " + number(doc.Data.Deleted) + " removed"
	}
	return nil
}

func cleanup(event *ts.CronEvent) error {
	if err := compactStrokes(event); err != nil {
		return err
	}
	t := now()
	stale := ts.Lte("Expires", t)
	removed, err := areas.BulkDelete(stale)
	if err != nil {
		return err
	}
	count, err := gallery.BulkDelete(stale)
	if err != nil {
		return err
	}
	removed += count
	count, err = actions.BulkDelete(ts.Lte("When", t-lifetime))
	if err != nil {
		return err
	}
	removed += count
	expired, err := prints.Query().Where(stale).Limit(50).Run()
	if err != nil {
		return err
	}
	for i := range expired.Items {
		if err = erase(&expired.Items[i]); err != nil {
			return err
		}
		removed++
	}
	page, err := files.List("stencils/", 100, "")
	if err != nil {
		return err
	}
	for _, file := range page.Items {
		created, err := time.Parse(time.RFC3339Nano, file.UpdatedAt)
		if err != nil {
			return err
		}
		if created.UnixMilli()+lifetime <= t {
			if _, err = files.Delete(file.Key); err != nil {
				return err
			}
			removed++
		}
	}
	summary := Maintenance{Ran: t, Deleted: removed}
	if _, err = records.Upsert(maintenanceID, summary, ""); err != nil {
		return err
	}
	_, err = ts.Realtime.Publish("gallery", "cleanup", summary)
	return err
}

//go:wasmexport on_start
func start() int32 {
	return ts.HandleStart(func(event *ts.StartEvent) error {
		if event.Instance == nil || event.Instance.Key != roomName {
			return nil
		}
		snapshot, err := snapshots.Query().First()
		if err != nil {
			return err
		}
		if snapshot != nil {
			room.preview = snapshot.Data
		}
		return nil
	})
}

//go:wasmexport on_stop
func stop() int32 {
	return ts.HandleStop(func(event *ts.StopEvent) error {
		_, err := ts.Log.Write("info", "Wall instance stopped", map[string]any{"reason": event.Reason, "windowEvents": room.limit.Events})
		return err
	})
}

//go:wasmexport before_upload
func authorizeUpload() int32 {
	return ts.HandleUploadAuth(ts.RequireUser(func(req *ts.Request) *ts.Response {
		if req.HeaderGet("X-Wall") != "studio" {
			return ts.Text(403, "Use the wall studio.")
		}
		if err := allow(req.User.ID); err != nil {
			return failure(err)
		}
		return ts.Text(200, "Ready")
	}))
}

func stencil(req *ts.Request) *ts.Response {
	if len(req.Uploads) != 1 {
		return ts.Text(400, "Choose one stencil.")
	}
	upload := req.Uploads[0]
	if !strings.HasPrefix(upload.Key, "stencils/") {
		return ts.Text(400, "Unknown stencil")
	}
	_, data, readErr := files.Get(upload.Key)
	if _, err := files.Delete(upload.Key); err != nil {
		return failure(err)
	}
	if readErr != nil {
		return failure(readErr)
	}
	if upload.SizeBytes > 256*1024 || strings.TrimSpace(strings.SplitN(upload.ContentType, ";", 2)[0]) != "text/plain" {
		return ts.Text(400, "Choose a plain text stencil.")
	}
	pixels := strings.NewReplacer("\r", "", "\n", "").Replace(string(data))
	if len(pixels) != 160 || strings.Trim(pixels, "01") != "" {
		return ts.Text(400, "Use 160 zeros and ones.")
	}
	return ts.Text(200, pixels).SetHeader("Cache-Control", "private, no-store")
}
