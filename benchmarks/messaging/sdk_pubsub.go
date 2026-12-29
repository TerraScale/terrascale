package main

import (
	"context"
	"encoding/json"
	"fmt"
	"strings"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

func joinSDKRoom(ctx context.Context, baseURL, key, room string) (*ts.ChannelSocket, *ts.Channel, error) {
	root, database, ok := strings.Cut(strings.TrimSuffix(baseURL, "/"), "/databases/")
	if !ok || database == "" || strings.Contains(database, "/") {
		return nil, nil, fmt.Errorf("the Go SDK benchmark requires a database URL ending in /databases/{name}")
	}
	client, err := ts.NewClient(ts.ClientOptions{URL: root, APIKey: key})
	if err != nil {
		return nil, nil, err
	}
	reconnect := false
	socket, err := client.DB(database).ConnectChannels(ctx, &ts.ChannelSocketOptions{Buffer: 65536, Reconnect: &reconnect})
	if err != nil {
		return nil, nil, err
	}
	ch, err := socket.Join(ctx, room)
	if err != nil {
		socket.Close()
		return nil, nil, err
	}
	select {
	case event, ok := <-ch.Events():
		if ok && event.Op == ts.ChannelOpSubscribed && event.Channel == room {
			return socket, ch, nil
		}
		err = fmt.Errorf("expected a subscription confirmation for %s", room)
	case <-ctx.Done():
		err = ctx.Err()
	}
	socket.Close()
	return nil, nil, err
}

func sdkChannelError(event ts.ChannelEvent, open bool) error {
	if !open {
		return fmt.Errorf("SDK socket closed unexpectedly")
	}
	if event.Op == ts.ChannelOpError {
		return event.Err()
	}
	return fmt.Errorf("unexpected SDK frame on %s: op=%s event=%s", event.Channel, event.Op, event.Event)
}

func awaitSDKInterest(ctx context.Context, cfg BenchConfig, pub, sub *ts.Channel) error {
	deadline, cancel := context.WithTimeout(ctx, cfg.PubSubTimeout)
	defer cancel()
	retry := time.NewTicker(cfg.settleWindow())
	defer retry.Stop()
	for {
		if err := pub.Broadcast(probeEvent, nil); err != nil {
			return err
		}
		select {
		case e, ok := <-sub.Events():
			if !ok || e.Op != ts.ChannelOpBroadcast || e.Event != probeEvent {
				return sdkChannelError(e, ok)
			}
			return nil
		case e, ok := <-pub.Events():
			return sdkChannelError(e, ok)
		case <-retry.C:
		case <-deadline.Done():
			return fmt.Errorf("subscriber did not receive the readiness probe: %w", deadline.Err())
		}
	}
}

func measureSDKDelivery(ctx context.Context, cfg BenchConfig, pf *PayloadFactory, pub, sub *ts.Channel, name string, count int) (time.Duration, error) {
	events := make([]ts.ChannelBroadcast, count)
	for i := range events {
		events[i] = ts.ChannelBroadcast{Event: "bench", Data: json.RawMessage(pf.BuildBytes(uint64(i + 1)))}
	}
	deadline, cancel := context.WithTimeout(ctx, cfg.PubSubTimeout)
	defer cancel()
	done := make(chan error, 1)
	start := time.Now()
	go func() {
		for i := 0; i < len(events); i += cfg.SDKBatchSize {
			if err := pub.BroadcastBatch(deadline, events[i:min(i+cfg.SDKBatchSize, len(events))]); err != nil {
				done <- fmt.Errorf("publish at offset %d: %w", i, err)
				return
			}
		}
		done <- nil
	}()
	var sent <-chan error = done
	for n := 0; n < count || sent != nil; {
		select {
		case err := <-sent:
			if err != nil {
				return 0, err
			}
			sent = nil
		case e, ok := <-pub.Events():
			return 0, sdkChannelError(e, ok)
		case e, ok := <-sub.Events():
			if !ok || e.Op != ts.ChannelOpBroadcast || e.Channel != name || e.Event != "bench" || n == count {
				return 0, sdkChannelError(e, ok)
			}
			n++
			if err := pf.VerifyPayloadBytes(e.Data, uint64(n)); err != nil {
				return 0, err
			}
		case <-deadline.Done():
			return 0, fmt.Errorf("SDK received %d/%d events: %w", n, count, deadline.Err())
		}
	}
	elapsed := time.Since(start)
	if cfg.CrossRegion && elapsed < cfg.oneWayFloor() {
		return 0, fmt.Errorf("SDK delivery took %s, below the simulated one-way floor of %s", elapsed, cfg.oneWayFloor())
	}
	select {
	case e, ok := <-sub.Events():
		return 0, sdkChannelError(e, ok)
	case e, ok := <-pub.Events():
		return 0, sdkChannelError(e, ok)
	case <-time.After(cfg.settleWindow()):
		return elapsed, nil
	}
}

func runSDKThroughput(res ScenarioResult, cfg BenchConfig, pf *PayloadFactory) ScenarioResult {
	res.BatchSize = cfg.SDKBatchSize
	res.Operations = 1 + (res.Messages-1)/cfg.SDKBatchSize
	fail := func(err error) ScenarioResult {
		res.Error = err.Error()
		return res
	}
	ctx, cancel := context.WithTimeout(context.Background(), 4*cfg.PubSubTimeout+2*cfg.settleWindow())
	defer cancel()
	name := "bench_" + cfg.RunID + "_sdk"
	subBase := cfg.TSBaseURL
	if cfg.CrossRegion {
		subBase = cfg.TSSubBaseURL
	}
	subSocket, sub, err := joinSDKRoom(ctx, subBase, cfg.TSAPIKey, name)
	if err != nil {
		return fail(err)
	}
	defer subSocket.Close()
	pubSocket, pub, err := joinSDKRoom(ctx, cfg.TSBaseURL, cfg.TSAPIKey, name)
	if err != nil {
		return fail(err)
	}
	defer pubSocket.Close()
	if err := awaitSDKInterest(ctx, cfg, pub, sub); err != nil {
		return fail(err)
	}
	if res.WarmupMsgs > 0 {
		if _, err := measureSDKDelivery(ctx, cfg, pf, pub, sub, name, res.WarmupMsgs); err != nil {
			return fail(fmt.Errorf("SDK warmup: %w", err))
		}
	}
	elapsed, err := measureSDKDelivery(ctx, cfg, pf, pub, sub, name, res.Messages)
	if err != nil {
		return fail(err)
	}
	res.Verified = true
	res.VerifyDetail = fmt.Sprintf("Go SDK BroadcastBatch delivered %d events plus %d warmup in sequence, every payload verified, no extra frames", res.Messages, res.WarmupMsgs)
	return FinalizeResult(res, nil, elapsed)
}
