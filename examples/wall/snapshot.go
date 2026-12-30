package main

import ts "github.com/TerraScale/terrascale/sdk/guest-go"

//go:wasmexport on_cron
func compact() int32 { return ts.HandleCron(cleanup) }

func compactStrokes(*ts.CronEvent) error {
	cutoff := key(now() - lifetime)
	doc, err := snapshots.Query().First()
	if err != nil {
		return err
	}
	board := blank()
	if doc != nil {
		board = doc.Data
	}
	for batch := 0; batch < 24; batch++ {
		page, err := readPage(func(limit int) (*ts.Page[Stroke], error) {
			return strokes.Query().Where(ts.Lt("K", cutoff)).Limit(limit).Run()
		})
		if err != nil || len(page.Items) == 0 {
			return err
		}
		ops := make([]ts.TransactionOp, 0, len(page.Items)+1)
		for _, item := range page.Items {
			board.paint(item.Data)
			ops = append(ops, strokes.DeleteOp(item.ID))
		}
		ops = append(ops, snapshots.UpsertOp(snapshotID, board))
		if _, err = ts.MainDB().Transaction(ops, false); err != nil {
			return err
		}
	}
	return nil
}
