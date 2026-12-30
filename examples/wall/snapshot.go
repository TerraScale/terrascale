package main

import ts "github.com/TerraScale/terrascale/sdk/guest-go"

//go:wasmexport on_cron
func compact() int32 { return ts.HandleCron(cleanup) }

func compactStrokes(*ts.CronEvent) error {
	cutoff := key(now() - 86400000)
	doc, err := snapshots.Query().First()
	if err != nil {
		return err
	}
	board := blank()
	if doc != nil {
		board = doc.Data
	}
	for batch := 0; batch < 8; batch++ {
		page, err := strokes.Query().Where(ts.Lt("K", cutoff)).Limit(90).Run()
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
