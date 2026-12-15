package main

import (
	"context"
	"fmt"
	"time"

	"github.com/nats-io/nats.go"
	"github.com/nats-io/nats.go/jetstream"
)

type dispatchCheck struct {
	consumers int
	published uint64
	retained  uint64
}

func (d *dispatchCheck) verify(cfg BenchConfig, result *ScenarioResult) {
	total := uint64(result.Messages + result.WarmupMsgs)
	d.consumers++
	d.published += total
	if result.Scenario != "durable-e2e-roundtrip" {
		d.retained += total - 1
	}
	if err := d.wait(cfg); err != nil {
		result.Verified = false
		result.Error = fmt.Sprintf("verify TerraScale queue handoff: %v", err)
		return
	}
	result.VerifyDetail += fmt.Sprintf(", JetStream R%d cumulative published=%d stored=%d", cfg.NatsReplicas, d.published, d.retained)
}

func (d *dispatchCheck) wait(cfg BenchConfig) error {
	ctx, cancel := context.WithTimeout(context.Background(), cfg.RequestTimeout)
	defer cancel()
	nc, err := nats.Connect(cfg.NatsURL, nats.Timeout(cfg.RequestTimeout), nats.NoReconnect())
	if err != nil {
		return err
	}
	defer nc.Close()
	js, err := jetstream.New(nc)
	if err != nil {
		return err
	}
	owners, err := js.Stream(ctx, "KV_TS_QUEUE_OWNERS")
	if err != nil {
		return fmt.Errorf("owner registry: %w", err)
	}
	kv := owners.CachedInfo()
	if err := cfg.checkReplication(kv.Config.Replicas, kv.Cluster); err != nil {
		return fmt.Errorf("owner registry: %w", err)
	}
	stream, err := js.Stream(ctx, "TS_QUEUES")
	if err != nil {
		return fmt.Errorf("queue stream: %w", err)
	}
	info := stream.CachedInfo()
	for {
		if info.State.LastSeq == d.published && info.State.Msgs == d.retained {
			if info.Config.Retention != jetstream.WorkQueuePolicy || info.Config.Storage != jetstream.FileStorage {
				return fmt.Errorf("expected a file-backed work queue")
			}
			if err := cfg.checkReplication(info.Config.Replicas, info.Cluster); err != nil {
				return err
			}
			consumers := stream.ListConsumers(ctx)
			count := 0
			for consumer := range consumers.Info() {
				count++
				if consumer.Config.AckPolicy != jetstream.AckExplicitPolicy || consumer.Config.Durable == "" {
					return fmt.Errorf("expected a durable consumer with explicit acknowledgement")
				}
				if err := cfg.checkReplication(consumer.Config.Replicas, consumer.Cluster); err != nil {
					return fmt.Errorf("queue consumer: %w", err)
				}
			}
			if err := consumers.Err(); err != nil {
				return err
			}
			if count != d.consumers {
				return fmt.Errorf("expected %d durable consumers, observed %d", d.consumers, count)
			}
			return nil
		}
		if info.State.LastSeq > d.published || ctx.Err() != nil {
			return fmt.Errorf("expected a dedicated queue stream with published=%d stored=%d, observed published=%d stored=%d", d.published, d.retained, info.State.LastSeq, info.State.Msgs)
		}
		select {
		case <-ctx.Done():
			continue
		case <-time.After(20 * time.Millisecond):
		}
		info, err = stream.Info(ctx)
		if err != nil {
			return err
		}
	}
}
