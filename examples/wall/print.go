package main

import (
	"crypto/subtle"
	"encoding/hex"
	"strings"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const printQueue = "wallprint"
const proofQueue = "wallproof"
const certificate = "WALL_CERT"

var prints = ts.CollectionOf[Print]("prints")
var files = ts.Files("files")

type Print struct {
	Visitor     string
	Pixels      string
	Expires     int64
	Job         string
	Removal     string
	File        string
	SignedBytes int
	ValidUntil  string
}

type Task struct {
	ID     string
	Remove bool
}

func requestPrint(req *ts.Request, visitor string, result *Report) error {
	area, err := tile("", req.FormValue("pixels"), "")
	if err != nil {
		return err
	}
	doc, err := prints.Insert(Print{Visitor: visitor, Pixels: area.Pixels, Expires: area.Expires})
	if err != nil {
		return err
	}
	sent, err := ts.Queues.Send(printQueue, Task{ID: doc.ID}, &ts.QueueSendOptions{DedupeKey: doc.ID})
	if err != nil {
		return err
	}
	result.Ticket = doc.ID
	result.Results["Queue"] = "Queued " + sent.ID
	return nil
}

//go:wasmexport on_queue_message
func queue() int32 {
	return ts.HandleQueue(func(event *ts.QueueEvent[Task]) error {
		task := event.Payload
		doc, err := prints.Get(task.ID, nil)
		if err != nil || doc == nil || doc.Data.Expires <= now() {
			return err
		}
		if doc.Data.Job == "" {
			job, err := ts.Jobs.ScheduleAfter("on_job", task, 2, "render-"+task.ID)
			if err != nil {
				return err
			}
			removal, err := ts.Jobs.ScheduleAfter("on_job", Task{ID: task.ID, Remove: true}, 900, "remove-"+task.ID)
			if err != nil {
				return err
			}
			_, err = prints.Update(task.ID, ts.Patch{"Job": job.ID, "Removal": removal.ID}, nil)
			if err != nil {
				return err
			}
		}
		_, err = ts.Queues.Send(proofQueue, task, &ts.QueueSendOptions{DedupeKey: task.ID})
		return err
	})
}

func svg(pixels string) []byte {
	const colors = "ffffff d1dae6 748297 172339 2158e8 38bdf8 0d9488 35d597 98d044 f5e450 f79838 e64343 f185b8 8854cb 84482c e8b48e"
	palette := strings.Split(colors, " ")
	var image strings.Builder
	image.WriteString(`<svg xmlns="http://www.w3.org/2000/svg" width="640" height="400" viewBox="0 0 16 10" shape-rendering="crispEdges">`)
	for i, c := range pixels {
		image.WriteString(`<rect x="` + number(i%16) + `" y="` + number(i/16) + `" width="1" height="1" fill="#` + palette[strings.IndexRune("0123456789abcdef", c)] + `"/>`)
	}
	image.WriteString("</svg>")
	return []byte(image.String())
}

//go:wasmexport on_job
func job() int32 {
	return ts.HandleJob(func(event *ts.JobEvent[Task]) error {
		task := event.Payload
		doc, err := prints.Get(task.ID, nil)
		if err != nil || doc == nil {
			return err
		}
		if task.Remove || doc.Data.Expires <= now() {
			return erase(doc)
		}
		return renderPrint(doc)
	})
}

func renderPrint(doc *ts.Doc[Print]) error {
	image := svg(doc.Data.Pixels)
	digest, err := ts.Crypto.Hash("sha256", image)
	if err != nil {
		return err
	}
	name := doc.ID + "/" + hex.EncodeToString(digest)
	receipt := []byte(`<print><tile Id="tile">` + name + `</tile></print>`)
	signature, err := ts.Crypto.Sign(certificate, "rsa-pkcs1-sha256", receipt)
	if err != nil {
		return err
	}
	valid, err := ts.Crypto.Verify(certificate, "rsa-pkcs1-sha256", receipt, signature)
	if err != nil {
		return err
	}
	if !valid {
		return &ts.Error{Code: ts.CodeInternal, Message: "Invalid receipt signature"}
	}
	cert, err := ts.Crypto.Certificate(certificate)
	if err != nil {
		return err
	}
	signed, err := ts.Crypto.SignXML(certificate, "tile", "rsa-sha256", receipt)
	if err != nil {
		return err
	}
	if _, err = files.Put(name+".svg", image, "image/svg+xml"); err != nil {
		return err
	}
	if _, err = files.Put(name+".xml", signed.SignedXML, "application/xml"); err != nil {
		return err
	}
	if _, err = prints.Update(doc.ID, ts.Patch{"File": name, "SignedBytes": len(signed.SignedXML), "ValidUntil": cert.NotAfter}, nil); err != nil {
		return err
	}
	_, err = ts.Realtime.Publish("gallery", "printed", struct{ Bytes int }{len(image)})
	return err
}

func ownerPrint(req *ts.Request, visitor string) (*ts.Doc[Print], error) {
	doc, err := prints.Get(req.FormValue("ticket"), nil)
	if err != nil {
		return nil, err
	}
	if doc == nil || doc.Data.Visitor != visitor || doc.Data.Expires <= now() {
		return nil, &ts.Error{Code: ts.CodeNotFound, Message: "Print expired"}
	}
	return doc, nil
}

func share(id, extension string) (string, error) {
	mac, err := ts.Crypto.HMAC("WALL_SIGN", "sha256", []byte(id+extension))
	if err != nil {
		return "", err
	}
	return hex.EncodeToString(mac), nil
}

func checkPrint(req *ts.Request, visitor string, result *Report) error {
	doc, err := ownerPrint(req, visitor)
	if err != nil {
		return err
	}
	print := doc.Data
	if print.Job == "" {
		result.Results["Queue consumer"] = "Waiting for a worker"
		return nil
	}
	result.Results["Queue consumer"] = "Scheduled " + print.Job
	job, err := ts.Jobs.Get(print.Job)
	if err != nil {
		return err
	}
	if job == nil {
		return &ts.Error{Code: ts.CodeNotFound, Message: "Rendering job missing"}
	}
	result.Results["Jobs"] = job.State + " · attempts " + number(job.Attempts)
	if print.File == "" {
		return nil
	}
	head, err := files.Head(print.File + ".svg")
	if err != nil {
		return err
	}
	if head == nil {
		return &ts.Error{Code: ts.CodeNotFound, Message: "Missing image"}
	}
	size := int64(4)
	_, prefix, err := files.GetRange(print.File+".svg", 0, &size)
	if err != nil {
		return err
	}
	if string(prefix) != "<svg" {
		return &ts.Error{Code: ts.CodeInternal, Message: "Bad image header"}
	}
	list, err := files.List(doc.ID+"/", 5, "")
	if err != nil {
		return err
	}
	result.Results["Files"] = number(len(list.Items)) + " files · " + key(head.SizeBytes) + " SVG bytes"
	result.Results["Crypto"] = "Verified · " + number(print.SignedBytes) + " XML bytes · " + print.ValidUntil
	for _, ext := range []string{".svg", ".xml"} {
		mac, err := share(doc.ID, ext)
		if err != nil {
			return err
		}
		link := "/wall/print/" + doc.ID + ext + "?mac=" + mac
		if ext == ".svg" {
			result.Download = link
		} else {
			result.Receipt = link
		}
	}
	return nil
}

func download(req *ts.Request) *ts.Response {
	id := req.PathValue("id")
	if len(id) != 30 || id[26:] != ".svg" && id[26:] != ".xml" {
		return ts.Text(404, "Unknown print")
	}
	mac, err := share(id[:26], id[26:])
	if err != nil {
		return failure(err)
	}
	if subtle.ConstantTimeCompare([]byte(mac), []byte(req.QueryParam("mac"))) != 1 {
		return ts.Text(403, "Invalid link")
	}
	if err = allow(id); err != nil {
		return failure(err)
	}
	doc, err := prints.Get(id[:26], nil)
	if err != nil {
		return failure(err)
	}
	if doc == nil || doc.Data.File == "" || doc.Data.Expires <= now() {
		return ts.Text(410, "Print expired")
	}
	meta, data, err := files.Get(doc.Data.File + id[26:])
	if err != nil {
		return failure(err)
	}
	return ts.Bytes(200, meta.ContentType, data).SetHeader("Content-Disposition", "attachment; filename="+id).SetHeader("Cache-Control", "private, no-store")
}

func review(visitor string, reject bool, result *Report) error {
	messages, err := ts.Queues.Receive(proofQueue, 1, 20)
	if err != nil {
		return err
	}
	if len(messages) == 0 {
		result.Results["Queue"] = "No proofs waiting"
		return nil
	}
	m := messages[0]
	lease, err := ts.Queues.Extend(proofQueue, m.ID, m.Lease, 40)
	if err != nil {
		return err
	}
	var task Task
	if err = m.DecodePayload(&task); err != nil {
		return err
	}
	doc, err := prints.Get(task.ID, nil)
	if err != nil {
		return err
	}
	if doc != nil && doc.Data.Visitor != visitor && doc.Data.Expires > now() {
		delay := 2.0
		if _, err = ts.Queues.Retry(proofQueue, m.ID, lease.Lease, &delay, "Waiting for owner"); err != nil {
			return err
		}
		result.Results["Queue"] = "Another proof is ahead of yours"
		return nil
	}
	if doc == nil || doc.Data.Expires <= now() || reject {
		if err = ts.Queues.DeadLetter(proofQueue, m.ID, lease.Lease, "Proof rejected or expired"); err != nil {
			return err
		}
		result.Results["Queue"] = "Proof sent to dead letters"
	} else if doc.Data.File == "" {
		delay := 2.0
		if _, err = ts.Queues.Retry(proofQueue, m.ID, lease.Lease, &delay, "Rendering"); err != nil {
			return err
		}
		result.Results["Queue"] = "Rendering · retry in 2 s"
	} else {
		meta, err := files.Head(doc.Data.File + ".svg")
		if err != nil {
			return err
		}
		if meta == nil {
			return &ts.Error{Code: ts.CodeNotFound, Message: "Missing proof"}
		}
		if err = ts.Queues.Ack(proofQueue, m.ID, lease.Lease); err != nil {
			return err
		}
		result.Results["Queue"] = "Checked " + key(meta.SizeBytes) + " bytes · acknowledged"
	}
	return nil
}

func erase(doc *ts.Doc[Print]) error {
	if doc.Data.File != "" {
		for _, ext := range []string{".svg", ".xml"} {
			if _, err := files.Delete(doc.Data.File + ext); err != nil {
				return err
			}
		}
	}
	_, err := prints.Delete(doc.ID, "")
	return err
}

func removePrint(req *ts.Request, visitor string, result *Report) error {
	doc, err := ownerPrint(req, visitor)
	if err != nil {
		return err
	}
	if doc.Data.Removal == "" || doc.Data.File == "" {
		return &ts.Error{Code: ts.CodeConflict, Message: "Print still rendering"}
	}
	cancel, err := ts.Jobs.Cancel(doc.Data.Removal)
	if err != nil {
		return err
	}
	if cancel.Cancelled {
		result.Results["Jobs"] = "Scheduled removal cancelled"
	}
	if err = erase(doc); err != nil {
		return err
	}
	result.Results["Files"] = "Print and receipt deleted"
	return nil
}
