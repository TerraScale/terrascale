package main

import (
	"context"
	"fmt"
	"sync/atomic"
	"time"

	"github.com/gorilla/websocket"
	"github.com/nats-io/nats.go"
)

const probeEvent = "probe"

var natsProbe = []byte(probeEvent)

func (cfg BenchConfig) oneWayFloor() time.Duration {
	return time.Duration(cfg.RouteRTTMs) * time.Millisecond * 9 / 20
}

func (cfg BenchConfig) settleWindow() time.Duration {
	return time.Duration(cfg.RouteRTTMs)*time.Millisecond*2 + 250*time.Millisecond
}

func connectNatsPubSub(cfg BenchConfig, url, role string) (*nats.Conn, *nats.Conn, error) {
	if !cfg.CrossRegion {
		pub, err := nats.Connect(url)
		if err != nil {
			return nil, nil, err
		}
		sub, err := nats.Connect(url)
		if err != nil {
			pub.Close()
			return nil, nil, err
		}
		return pub, sub, nil
	}
	opts := func(name string) []nats.Option {
		return []nats.Option{nats.Name(fmt.Sprintf("bench-%s-%s-%s", role, name, cfg.RunID)), nats.NoReconnect(), nats.DontRandomize(), nats.Timeout(cfg.RequestTimeout)}
	}
	pub, err := nats.Connect(url, opts("pub")...)
	if err != nil {
		return nil, nil, fmt.Errorf("publisher broker: %w", err)
	}
	sub, err := nats.Connect(cfg.NatsSubURL, opts("sub")...)
	if err != nil {
		pub.Close()
		return nil, nil, fmt.Errorf("subscriber broker: %w", err)
	}
	if err := checkNatsRoute(pub, sub); err != nil {
		pub.Close()
		sub.Close()
		return nil, nil, err
	}
	return pub, sub, nil
}

func checkNatsRoute(pub, sub *nats.Conn) error {
	pubServer, subServer := pub.ConnectedServerName(), sub.ConnectedServerName()
	switch {
	case !pub.IsConnected() || !sub.IsConnected():
		return fmt.Errorf("a client disconnected: publisher=%s subscriber=%s", pub.Status(), sub.Status())
	case pubServer == "" || pubServer == subServer:
		return fmt.Errorf("publisher on %q and subscriber on %q, expected two different brokers", pubServer, subServer)
	case pub.Stats().Reconnects != 0 || sub.Stats().Reconnects != 0:
		return fmt.Errorf("clients reconnected during the run")
	}
	return nil
}

func natsRouteLabel(pub, sub *nats.Conn) string {
	return fmt.Sprintf("publisher broker %s, subscriber broker %s", pub.ConnectedServerName(), sub.ConnectedServerName())
}

func awaitNatsInterest(cfg BenchConfig, pub *nats.Conn, subj string, ready <-chan struct{}) error {
	deadline := time.After(cfg.PubSubTimeout)
	tick := time.NewTicker(20 * time.Millisecond)
	defer tick.Stop()
	for {
		if err := pub.Publish(subj, natsProbe); err != nil {
			return err
		}
		select {
		case <-ready:
			time.Sleep(cfg.settleWindow())
			return nil
		case <-deadline:
			return fmt.Errorf("subscriber interest did not reach the publisher broker within %s", cfg.PubSubTimeout)
		case <-tick.C:
		}
	}
}

func dialTSPubSub(ctx context.Context, cfg BenchConfig, client *tsClient, channel string) (*websocket.Conn, *websocket.Conn, error) {
	subClient := client
	if cfg.CrossRegion {
		subCfg := cfg
		subCfg.TSBaseURL = cfg.TSSubBaseURL
		subClient = newTSClient(subCfg)
	}
	subConn, err := subClient.dialChannelWS(ctx, channel)
	if err != nil {
		return nil, nil, fmt.Errorf("subscriber ws connect: %w", err)
	}
	pubConn, err := client.dialChannelWS(ctx, channel)
	if err != nil {
		_ = subConn.Close()
		return nil, nil, fmt.Errorf("publisher ws connect: %w", err)
	}
	return subConn, pubConn, nil
}

func tsRouteLabel(cfg BenchConfig) string {
	return fmt.Sprintf("publisher API %s, subscriber API %s", cfg.TSBaseURL, cfg.TSSubBaseURL)
}

func awaitTSInterest(cfg BenchConfig, pubConn *websocket.Conn, channel string, ready <-chan struct{}, pubErr, subErr <-chan error) error {
	probe := []byte(fmt.Sprintf(`{"op":"broadcast","channel":%q,"event":%q,"data":null}`, channel, probeEvent))
	deadline := time.After(cfg.PubSubTimeout)
	tick := time.NewTicker(50 * time.Millisecond)
	defer tick.Stop()
	for {
		if err := pubConn.WriteMessage(websocket.TextMessage, probe); err != nil {
			return err
		}
		select {
		case <-ready:
			time.Sleep(cfg.settleWindow())
			return nil
		case err := <-pubErr:
			return err
		case err := <-subErr:
			return err
		case <-deadline:
			return fmt.Errorf("the subscriber API did not receive a probe from the publisher API within %s", cfg.PubSubTimeout)
		case <-tick.C:
		}
	}
}

func signalOnce(flag *atomic.Bool, ch chan struct{}) {
	if flag.CompareAndSwap(false, true) {
		close(ch)
	}
}

func checkCrossRegionLatency(cfg BenchConfig, samples []int64) error {
	floor := cfg.oneWayFloor()
	for i, ns := range samples {
		if time.Duration(ns) < floor {
			return fmt.Errorf("sample %d took %s, below the %s one-way floor, so it did not cross the delayed route", i, time.Duration(ns), floor)
		}
	}
	return nil
}

func checkNoExtra(cfg BenchConfig, what string, counted func() int64, expected int64) error {
	time.Sleep(cfg.settleWindow())
	if got := counted(); got != expected {
		return fmt.Errorf("%s: received %d, expected exactly %d after settling", what, got, expected)
	}
	return nil
}
