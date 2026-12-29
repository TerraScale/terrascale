package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"strings"
	"time"

	"github.com/nats-io/nats.go"
	"github.com/nats-io/nats.go/jetstream"
)

type leaderPlacement struct {
	Queue          string
	ConsumerName   string
	StreamLeader   string
	ConsumerLeader string
}

func (p *leaderPlacement) String() string {
	return fmt.Sprintf("stream leader=%s consumer leader=%s", p.StreamLeader, p.ConsumerLeader)
}

func queueToken(queue string) string {
	sum := sha256.Sum256([]byte(queue))
	return hex.EncodeToString(sum[:16])
}

func tsE2EQueue(cfg BenchConfig) string {
	return fmt.Sprintf("bench_%s_e2e", cfg.RunID)
}

func observeTerraScaleLeaders(cfg BenchConfig, queue string) (*leaderPlacement, error) {
	ctx, cancel := context.WithTimeout(context.Background(), cfg.RequestTimeout)
	defer cancel()
	nc, err := nats.Connect(cfg.NatsURL, nats.Timeout(cfg.RequestTimeout), nats.NoReconnect())
	if err != nil {
		return nil, err
	}
	defer nc.Close()
	js, err := jetstream.New(nc)
	if err != nil {
		return nil, err
	}
	stream, err := js.Stream(ctx, "TS_QUEUES")
	if err != nil {
		return nil, fmt.Errorf("queue stream: %w", err)
	}
	info := stream.CachedInfo()
	if err := cfg.checkReplication(info.Config.Replicas, info.Cluster); err != nil {
		return nil, fmt.Errorf("queue stream: %w", err)
	}
	suffix := "_" + queueToken(queue)
	var found *jetstream.ConsumerInfo
	consumers := stream.ListConsumers(ctx)
	for c := range consumers.Info() {
		if strings.HasSuffix(c.Name, suffix) {
			if found != nil {
				return nil, fmt.Errorf("several consumers match queue %s", queue)
			}
			found = c
		}
	}
	if err := consumers.Err(); err != nil {
		return nil, err
	}
	if found == nil {
		return nil, fmt.Errorf("no durable consumer for queue %s", queue)
	}
	if err := cfg.checkReplication(found.Config.Replicas, found.Cluster); err != nil {
		return nil, fmt.Errorf("queue consumer: %w", err)
	}
	return &leaderPlacement{
		Queue:          queue,
		ConsumerName:   found.Name,
		StreamLeader:   info.Cluster.Leader,
		ConsumerLeader: found.Cluster.Leader,
	}, nil
}

func stepDownTo(nc *nats.Conn, subject, server string, timeout time.Duration) error {
	body, _ := json.Marshal(map[string]any{"placement": map[string]any{"preferred": server}})
	msg, err := nc.Request(subject, body, timeout)
	if err != nil {
		return fmt.Errorf("%s: %w", subject, err)
	}
	var resp struct {
		Success bool `json:"success"`
		Error   *struct {
			Code        int    `json:"code"`
			Description string `json:"description"`
		} `json:"error"`
	}
	if err := json.Unmarshal(msg.Data, &resp); err != nil {
		return fmt.Errorf("%s: %w", subject, err)
	}
	if resp.Error != nil {
		return fmt.Errorf("%s: %s (%d)", subject, resp.Error.Description, resp.Error.Code)
	}
	if !resp.Success {
		return fmt.Errorf("%s: stepdown not accepted", subject)
	}
	return nil
}

func moveLeader(nc *nats.Conn, subject, want string, timeout time.Duration, current func(context.Context) (string, error)) error {
	read := func() (string, error) {
		ctx, cancel := context.WithTimeout(context.Background(), timeout)
		defer cancel()
		return current(ctx)
	}
	leader, err := read()
	if err != nil {
		return err
	}
	var stepErr error
	for attempt := 0; attempt < 5 && leader != want; attempt++ {
		if stepErr = stepDownTo(nc, subject, want, timeout); stepErr != nil {
			time.Sleep(time.Second)
			if leader, err = read(); err != nil {
				return err
			}
			continue
		}
		deadline := time.Now().Add(timeout)
		for time.Now().Before(deadline) {
			time.Sleep(50 * time.Millisecond)
			if leader, err = read(); err == nil && leader == want {
				break
			}
		}
	}
	if leader != want {
		return fmt.Errorf("leader is %q, wanted %q (last stepdown error: %v)", leader, want, stepErr)
	}
	return nil
}

func nativeLeaders(ctx context.Context, stream jetstream.Stream, cons jetstream.Consumer) (string, string, error) {
	info, err := stream.Info(ctx)
	if err != nil {
		return "", "", err
	}
	cinfo, err := cons.Info(ctx)
	if err != nil {
		return "", "", err
	}
	if info.Cluster == nil || cinfo.Cluster == nil {
		return "", "", errors.New("JetStream reported no cluster")
	}
	return info.Cluster.Leader, cinfo.Cluster.Leader, nil
}

func placeNativeLeaders(cfg BenchConfig, nc *nats.Conn, stream jetstream.Stream, cons jetstream.Consumer) error {
	want := cfg.Leaders
	if want == nil || want.StreamLeader == "" || want.ConsumerLeader == "" {
		return errors.New("TerraScale queue leaders were not observed; durable-e2e-roundtrip on TerraScale must pass first")
	}
	name := stream.CachedInfo().Config.Name
	if err := moveLeader(nc, "$JS.API.STREAM.LEADER.STEPDOWN."+name, want.StreamLeader, cfg.RequestTimeout, func(ctx context.Context) (string, error) {
		s, _, err := nativeLeaders(ctx, stream, cons)
		return s, err
	}); err != nil {
		return fmt.Errorf("native stream leader: %w", err)
	}
	if err := moveLeader(nc, "$JS.API.CONSUMER.LEADER.STEPDOWN."+name+"."+cons.CachedInfo().Name, want.ConsumerLeader, cfg.RequestTimeout, func(ctx context.Context) (string, error) {
		_, c, err := nativeLeaders(ctx, stream, cons)
		return c, err
	}); err != nil {
		return fmt.Errorf("native consumer leader: %w", err)
	}
	return checkNativeLeaders(cfg, stream, cons)
}

func checkNativeLeaders(cfg BenchConfig, stream jetstream.Stream, cons jetstream.Consumer) error {
	ctx, cancel := context.WithTimeout(context.Background(), cfg.RequestTimeout)
	defer cancel()
	s, c, err := nativeLeaders(ctx, stream, cons)
	if err != nil {
		return err
	}
	if s != cfg.Leaders.StreamLeader || c != cfg.Leaders.ConsumerLeader {
		return fmt.Errorf("native stream leader=%s consumer leader=%s, TerraScale %s", s, c, cfg.Leaders)
	}
	return nil
}

func checkAllLeaders(cfg BenchConfig, stream jetstream.Stream, cons jetstream.Consumer) error {
	if err := checkNativeLeaders(cfg, stream, cons); err != nil {
		return err
	}
	now, err := observeTerraScaleLeaders(cfg, cfg.Leaders.Queue)
	if err != nil {
		return fmt.Errorf("TerraScale leaders: %w", err)
	}
	if now.StreamLeader != cfg.Leaders.StreamLeader || now.ConsumerLeader != cfg.Leaders.ConsumerLeader {
		return fmt.Errorf("TerraScale leaders moved during the native run: was %s, now %s", cfg.Leaders, now)
	}
	return nil
}
