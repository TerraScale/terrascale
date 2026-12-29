package main

import (
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"flag"
	"fmt"
	"os"
	"runtime"
	"strconv"
	"strings"
	"text/tabwriter"
	"time"
)

var allScenarioNames = []string{
	"durable-single-seq",
	"durable-single-conc",
	"durable-batch-seq",
	"durable-batch-conc",
	"durable-e2e-roundtrip",
	"pubsub-latency",
	"pubsub-throughput",
}

type ReportEnvironment struct {
	Method          string `json:"method"`
	GoMaxProcs      int    `json:"goMaxProcs"`
	TimestampUTC    string `json:"timestampUtc"`
	RunID           string `json:"runId"`
	GOOS            string `json:"goos"`
	GOARCH          string `json:"goarch"`
	NumCPU          int    `json:"numCpu"`
	GoVersion       string `json:"goVersion"`
	NatsVersion     string `json:"natsVersion,omitempty"`
	NatsStoreDir    string `json:"natsStoreDir,omitempty"`
	NatsSyncAlways  *bool  `json:"natsSyncAlways,omitempty"`
	NatsReplicas    int    `json:"natsReplicas,omitempty"`
	TSBaseURL       string `json:"tsBaseUrl,omitempty"`
	HTTPCompression bool   `json:"httpCompression"`
	PayloadBytes    int    `json:"payloadBytes"`
	BatchSize       int    `json:"batchSize"`
	Concurrency     int    `json:"concurrency"`
	BatchConc       int    `json:"batchConcurrency"`
	RouteRTTMs      *int   `json:"simulatedRouteRttMs,omitempty"`
	Placement       string `json:"leaderPlacement,omitempty"`
	Scope           string `json:"scope,omitempty"`
	TSSubBaseURL    string `json:"tsSubscriberBaseUrl,omitempty"`
	ChannelLimits   string `json:"tsChannelLimits,omitempty"`
	SDKBatchSize    int    `json:"tsSdkBatchSize,omitempty"`
	BrokerCPUs      string `json:"brokerCpus,omitempty"`
}

type ComparisonRow struct {
	Scenario      string  `json:"scenario"`
	TSMsgsPerSec  float64 `json:"tsMsgsPerSec"`
	NatsMsgsPerS  float64 `json:"natsMsgsPerSec"`
	ThrRatioTSVsN float64 `json:"throughputRatioTsOverNats"`
	TSP50Ms       float64 `json:"tsP50Ms,omitempty"`
	NatsP50Ms     float64 `json:"natsP50Ms,omitempty"`
	P50RatioTSVsN float64 `json:"p50RatioTsOverNats,omitempty"`
	TSP99Ms       float64 `json:"tsP99Ms,omitempty"`
	NatsP99Ms     float64 `json:"natsP99Ms,omitempty"`
	P99RatioTSVsN float64 `json:"p99RatioTsOverNats,omitempty"`
	Caveat        string  `json:"caveat"`
}

type BenchReport struct {
	Environment ReportEnvironment `json:"environment"`
	Results     []ScenarioResult  `json:"results"`
	Comparison  []ComparisonRow   `json:"comparison,omitempty"`
}

func newRunID() string {
	var b [12]byte
	_, _ = rand.Read(b[:])
	return hex.EncodeToString(b[:])
}

func parseScenarios(raw string) (map[string]bool, error) {
	selected := make(map[string]bool)
	valid := make(map[string]bool, len(allScenarioNames))
	for _, s := range allScenarioNames {
		valid[s] = true
	}
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" || trimmed == "all" {
		for _, s := range allScenarioNames {
			selected[s] = true
		}
		return selected, nil
	}
	for _, part := range strings.Split(trimmed, ",") {
		name := strings.TrimSpace(part)
		if name == "" {
			continue
		}
		if !valid[name] {
			return nil, fmt.Errorf("unknown scenario %q (valid: %s)", name, strings.Join(allScenarioNames, ", "))
		}
		selected[name] = true
	}
	if len(selected) == 0 {
		return nil, fmt.Errorf("no scenarios selected")
	}
	return selected, nil
}

func main() {
	var cfg BenchConfig
	var scenariosRaw string
	var reqTimeoutSec int
	var pubsubTimeoutSec int
	var routeRTT string
	var channelLimits string
	var brokerCPUs string
	var compareModes bool
	var modeLabel string
	var drainCount int
	var compareScenarios string

	flag.StringVar(&cfg.Target, "target", "auto", "auto, nats, terrascale, or both")
	flag.StringVar(&scenariosRaw, "scenarios", "all", "all or comma-separated scenario names")
	flag.IntVar(&cfg.PayloadBytes, "payload-bytes", 256, "target JSON payload size in bytes")
	flag.IntVar(&cfg.BatchSize, "batch-size", 100, "messages per batch (1..250)")
	flag.IntVar(&cfg.Concurrency, "concurrency", 16, "concurrent workers for durable-single-conc")
	flag.IntVar(&cfg.BatchConcurrency, "batch-concurrency", 8, "concurrent workers for durable-batch-conc")
	flag.IntVar(&cfg.WarmupSingle, "warmup-single", 200, "warmup messages for durable-single-seq")
	flag.IntVar(&cfg.CountSingle, "count-single", 2000, "measured messages for durable-single-seq")
	flag.IntVar(&cfg.WarmupConc, "warmup-conc", 400, "warmup messages for durable-single-conc")
	flag.IntVar(&cfg.CountConc, "count-conc", 4000, "measured messages for durable-single-conc")
	flag.IntVar(&cfg.WarmupBatches, "warmup-batches", 10, "warmup batches for durable-batch-seq")
	flag.IntVar(&cfg.CountBatches, "count-batches", 100, "measured batches for durable-batch-seq")
	flag.IntVar(&cfg.WarmupBatchesConc, "warmup-batches-conc", 16, "warmup batches for durable-batch-conc")
	flag.IntVar(&cfg.CountBatchesConc, "count-batches-conc", 200, "measured batches for durable-batch-conc")
	flag.IntVar(&cfg.WarmupE2E, "warmup-e2e", 100, "warmup cycles for durable-e2e-roundtrip")
	flag.IntVar(&cfg.CountE2E, "count-e2e", 1000, "measured cycles for durable-e2e-roundtrip")
	flag.IntVar(&cfg.WarmupPubSubLat, "warmup-pubsub-lat", 200, "warmup messages for pubsub-latency")
	flag.IntVar(&cfg.CountPubSubLat, "count-pubsub-lat", 2000, "measured messages for pubsub-latency")
	flag.IntVar(&cfg.WarmupPubSubThr, "warmup-pubsub-thr", 1000, "warmup messages for pubsub-throughput")
	flag.IntVar(&cfg.SDKBatchSize, "ts-sdk-batch-size", 0, "use the TerraScale Go SDK for pubsub-throughput with this many events per BroadcastBatch call (0 keeps the standard WebSocket client)")
	flag.IntVar(&cfg.CountPubSubThr, "count-pubsub-thr", 50000, "measured messages for pubsub-throughput")
	flag.StringVar(&cfg.NatsURL, "nats-url", "", "external NATS URL (env: NATS_URL, otherwise starts a local server)")
	flag.IntVar(&cfg.NatsReplicas, "nats-replicas", 1, "copies of each benchmark stream and durable consumer (1 or 3, requires a cluster for 3)")
	flag.BoolVar(&cfg.VerifyDispatch, "verify-dispatch", false, "verify full handoff on a dedicated, initially empty JetStream cluster shared with TerraScale")
	flag.StringVar(&cfg.NatsServerBin, "nats-server-bin", os.Getenv("NATS_SERVER_BIN"), "path to nats-server binary")
	flag.StringVar(&cfg.NatsStoreDir, "nats-store-dir", os.Getenv("NATS_STORE_DIR"), "parent directory for JetStream file store")
	flag.BoolVar(&cfg.NatsSyncAlways, "nats-sync-always", false, "enable JetStream sync_interval=always per-write fsync")
	flag.StringVar(&cfg.TSBaseURL, "ts-base-url", os.Getenv("TS_DB_BASE_URL"), "Disposable TerraScale database base URL (env: TS_DB_BASE_URL)")
	flag.StringVar(&cfg.TSAPIKey, "ts-api-key", "", "TerraScale API key (env: TS_API_KEY)")
	flag.BoolVar(&cfg.HTTPCompression, "http-compression", false, "enable Accept-Encoding gzip on TerraScale HTTP client")
	flag.IntVar(&reqTimeoutSec, "request-timeout-sec", 15, "per-request timeout in seconds")
	flag.IntVar(&pubsubTimeoutSec, "pubsub-timeout-sec", 30, "pub/sub drain timeout in seconds")
	flag.StringVar(&cfg.JSONOut, "json-out", "", "optional path to write JSON benchmark report")
	flag.BoolVar(&cfg.MatchLeaders, "match-native-leaders", false, "disposable local cluster only, set by run.sh --local-cluster: run TerraScale first, observe its durable-e2e-roundtrip queue stream and consumer leaders without moving them, then move the leaders of the fresh native benchmark stream and consumer to the same brokers")
	flag.StringVar(&routeRTT, "simulated-route-rtt-ms", "", "report only, set by run.sh --local-cluster --regional-rtt-ms: round trip added to every inter-broker route")
	flag.BoolVar(&cfg.CrossRegion, "cross-region-pubsub", false, "disposable local cluster only, set by run.sh --local-cluster --cross-region-pubsub: publish through the first broker and TerraScale API, subscribe through the second")
	flag.StringVar(&cfg.TSSubBaseURL, "ts-sub-base-url", "", "set by run.sh --local-cluster --cross-region-pubsub: subscriber database base URL on the second TerraScale API")
	flag.StringVar(&cfg.NatsSubURL, "nats-sub-url", "", "set by run.sh --local-cluster --cross-region-pubsub: subscriber URL on the second broker")
	flag.StringVar(&channelLimits, "ts-channel-limits", "", "report only, set by run.sh --local-cluster: TerraScale channel limits raised for the benchmark")
	flag.StringVar(&brokerCPUs, "broker-cpu-placement", "", "report only, set by run.sh --local-cluster --shared-host-cpus")
	flag.BoolVar(&compareModes, "compare-modes", false, "run TerraScale queue mode comparison suite")
	flag.StringVar(&modeLabel, "mode-label", "db", "mode label for --compare-modes")
	flag.IntVar(&drainCount, "drain-count", 100000, "backlog size for drain-100k in --compare-modes")
	flag.StringVar(&compareScenarios, "compare-scenarios", "all", "comma-separated scenarios for --compare-modes")
	flag.Parse()
	if cfg.TSAPIKey == "" {
		cfg.TSAPIKey = os.Getenv("TS_API_KEY")
	}
	if cfg.NatsURL == "" {
		cfg.NatsURL = os.Getenv("NATS_URL")
	}

	if compareModes {
		if cfg.TSBaseURL == "" || cfg.TSAPIKey == "" {
			fmt.Fprintln(os.Stderr, "error: --compare-modes requires --ts-base-url and --ts-api-key")
			os.Exit(2)
		}
		if err := runCompareModes(cfg, modeLabel, drainCount, compareScenarios); err != nil {
			fmt.Fprintf(os.Stderr, "error: %v\n", err)
			os.Exit(1)
		}
		return
	}

	if flag.NArg() != 0 {
		fmt.Fprintln(os.Stderr, "error: positional arguments are not supported")
		os.Exit(2)
	}
	flag.VisitAll(func(f *flag.Flag) {
		if n, ok := f.Value.(flag.Getter).Get().(int); ok {
			minimum := 1
			if strings.HasPrefix(f.Name, "warmup-") || f.Name == "ts-sdk-batch-size" {
				minimum = 0
			}
			if n < minimum {
				fmt.Fprintf(os.Stderr, "error: --%s must be at least %d\n", f.Name, minimum)
				os.Exit(2)
			}
		}
	})

	if cfg.BatchSize < 1 || cfg.BatchSize > 250 {
		fmt.Fprintf(os.Stderr, "error: --batch-size must be in 1..250 (got %d)\n", cfg.BatchSize)
		os.Exit(2)
	}
	if cfg.PayloadBytes < 64 || cfg.PayloadBytes > 60000 {
		fmt.Fprintf(os.Stderr, "error: --payload-bytes must be in 64..60000 (got %d)\n", cfg.PayloadBytes)
		os.Exit(2)
	}

	scenarios, err := parseScenarios(scenariosRaw)
	if err != nil {
		fmt.Fprintf(os.Stderr, "error: %v\n", err)
		os.Exit(2)
	}
	cfg.Scenarios = scenarios
	cfg.RequestTimeout = time.Duration(reqTimeoutSec) * time.Second
	cfg.PubSubTimeout = time.Duration(pubsubTimeoutSec) * time.Second
	cfg.RunID = newRunID()
	cfg.RouteRTTMs = -1
	if routeRTT != "" {
		if cfg.RouteRTTMs, err = strconv.Atoi(routeRTT); err != nil || cfg.RouteRTTMs < 0 {
			fmt.Fprintln(os.Stderr, "error: --simulated-route-rtt-ms must be a non-negative integer")
			os.Exit(2)
		}
	}

	runNats := false
	runTS := false
	switch cfg.Target {
	case "auto":
		runNats = true
		runTS = cfg.TSBaseURL != ""
	case "nats":
		runNats = true
	case "terrascale":
		runTS = true
	case "both":
		runNats = true
		runTS = true
	default:
		fmt.Fprintf(os.Stderr, "error: unknown --target %q (use auto, nats, terrascale, or both)\n", cfg.Target)
		os.Exit(2)
	}

	if cfg.SDKBatchSize > cfg.CountPubSubThr || (cfg.SDKBatchSize > 0 && (!runTS || !cfg.Scenarios["pubsub-throughput"])) {
		fmt.Fprintln(os.Stderr, "error: --ts-sdk-batch-size needs the TerraScale pubsub-throughput scenario and a size between 1 and --count-pubsub-thr, or 0 to disable")
		os.Exit(2)
	}
	if cfg.NatsReplicas != 1 && cfg.NatsReplicas != 3 {
		fmt.Fprintln(os.Stderr, "error: --nats-replicas must be 1 or 3")
		os.Exit(2)
	}
	if cfg.VerifyDispatch && (!runNats || !runTS || cfg.NatsURL == "") {
		fmt.Fprintln(os.Stderr, "error: --verify-dispatch requires both targets and a shared dedicated NATS_URL")
		os.Exit(2)
	}
	if cfg.MatchLeaders && (!cfg.VerifyDispatch || cfg.NatsReplicas != 3) {
		fmt.Fprintln(os.Stderr, "error: --match-native-leaders requires the disposable local R3 cluster with --verify-dispatch")
		os.Exit(2)
	}
	if cfg.MatchLeaders && cfg.Scenarios["durable-e2e-roundtrip"] && cfg.WarmupE2E < 1 {
		fmt.Fprintln(os.Stderr, "error: --match-native-leaders needs --warmup-e2e of at least 1 so leaders exist before timing")
		os.Exit(2)
	}
	if cfg.CrossRegion {
		for name := range cfg.Scenarios {
			if !strings.HasPrefix(name, "pubsub-") {
				fmt.Fprintf(os.Stderr, "error: --cross-region-pubsub runs only pubsub-* scenarios (got %s)\n", name)
				os.Exit(2)
			}
		}
		if !runNats || !runTS || cfg.NatsURL == "" || cfg.NatsSubURL == "" || cfg.TSSubBaseURL == "" || cfg.RouteRTTMs < 1 {
			fmt.Fprintln(os.Stderr, "error: --cross-region-pubsub requires both targets, two brokers, two TerraScale APIs and --simulated-route-rtt-ms of at least 1")
			os.Exit(2)
		}
	} else if cfg.NatsSubURL != "" || cfg.TSSubBaseURL != "" {
		fmt.Fprintln(os.Stderr, "error: --nats-sub-url and --ts-sub-base-url require --cross-region-pubsub")
		os.Exit(2)
	}
	if runNats && cfg.NatsReplicas == 3 && cfg.NatsURL == "" {
		fmt.Fprintln(os.Stderr, "error: --nats-replicas=3 requires NATS_URL or --nats-url for a JetStream cluster")
		os.Exit(2)
	}
	if runNats && cfg.NatsURL != "" && cfg.NatsSyncAlways {
		fmt.Fprintln(os.Stderr, "error: --nats-sync-always only configures the managed local server")
		os.Exit(2)
	}
	if runTS && cfg.TSBaseURL == "" {
		fmt.Fprintln(os.Stderr, "error: TerraScale target requires TS_DB_BASE_URL env var or --ts-base-url flag")
		os.Exit(2)
	}
	if runTS && cfg.TSAPIKey == "" {
		fmt.Fprintln(os.Stderr, "error: TerraScale target requires TS_API_KEY env var or --ts-api-key flag")
		os.Exit(2)
	}

	pf := NewPayloadFactory(cfg.PayloadBytes)
	env := ReportEnvironment{
		GoMaxProcs:      runtime.GOMAXPROCS(0),
		Method:          "Latency is per operation. A TerraScale send confirms the database commit, with broker dispatch asynchronous when configured. Direct JetStream confirms the file-backed work queue write. Batches compare one HTTP request with pipelined publishes. Storage sync policies can differ. MiB/s counts JSON payloads only.",
		TimestampUTC:    time.Now().UTC().Format(time.RFC3339),
		RunID:           cfg.RunID,
		GOOS:            runtime.GOOS,
		GOARCH:          runtime.GOARCH,
		NumCPU:          runtime.NumCPU(),
		GoVersion:       runtime.Version(),
		TSBaseURL:       cfg.TSBaseURL,
		HTTPCompression: cfg.HTTPCompression,
		PayloadBytes:    pf.SampleBytes(),
		BatchSize:       cfg.BatchSize,
		Concurrency:     cfg.Concurrency,
		BatchConc:       cfg.BatchConcurrency,
		ChannelLimits:   channelLimits,
		SDKBatchSize:    cfg.SDKBatchSize,
		BrokerCPUs:      brokerCPUs,
	}

	if cfg.VerifyDispatch {
		env.Method += " After timing, each durable scenario verifies the owner registry and waits for all committed jobs to reach the shared JetStream queue."
	}
	if cfg.RouteRTTMs >= 0 {
		env.RouteRTTMs = &cfg.RouteRTTMs
		env.Scope = fmt.Sprintf("Single host. Three local brokers whose routes all pass through loopback relays adding %d ms round trip (%d ms each way). The benchmark and TerraScale both connect to the same seed broker with no added delay, so only broker-to-broker replication and forwarding pay the simulated distance. pubsub-* scenarios keep publisher and subscriber on that seed broker or on one TerraScale server, so they never cross a delayed route and are not a cross-region measurement.", cfg.RouteRTTMs, cfg.RouteRTTMs/2)
	}
	if cfg.CrossRegion {
		env.TSSubBaseURL = cfg.TSSubBaseURL
		env.Scope = fmt.Sprintf("Single host, cross-region pub/sub. Three local brokers whose routes all pass through loopback relays adding %d ms round trip (%d ms each way). Native NATS publishes on the first broker and subscribes on the second. TerraScale publishes through an API connected to the first broker and subscribes through a second API connected to the second broker, on one replicated tenant and database with the same key. Every message crosses one delayed route; publisher and subscriber clients reach their brokers or APIs with no added delay.", cfg.RouteRTTMs, cfg.RouteRTTMs/2)
		env.Method += fmt.Sprintf(" Cross-region pub/sub waits until a probe crosses the route before warmup, verifies every payload, sequence, event and count with no extras after a %s settle, checks each latency sample against a %s one-way floor, and confirms both NATS clients stayed on different brokers.", cfg.settleWindow(), cfg.oneWayFloor())
	}
	if cfg.MatchLeaders {
		env.Placement = "TerraScale runs first. Its queue stream and consumer leaders are observed and never moved. The native benchmark stream and consumer are created fresh, then their leaders are moved to those same brokers with JetStream leader stepdown to a preferred server. Both are checked again after timing."
		cfg.Leaders = new(leaderPlacement)
	}
	env.Method += " durable-e2e-roundtrip times send, receive and double ack per message on both targets and reports per-phase percentiles; a TerraScale send returns after the local commit, so its JetStream dispatch time lands in the receive phase."
	if cfg.SDKBatchSize > 0 {
		env.Method += fmt.Sprintf(" TerraScale pubsub-throughput uses the Go SDK at both ends. Each BroadcastBatch call writes up to %d individually masked WebSocket frames. The timed interval includes SDK encoding, transfer and payload verification. Native NATS uses one Publish per event.", cfg.SDKBatchSize)
	} else if runTS && cfg.Scenarios["pubsub-throughput"] {
		env.Method += fmt.Sprintf(" The WebSocket throughput reader buffers up to %d frames while a second goroutine decodes and verifies them in order. Timing includes verification.", pendingFrameLimit(pf))
	}
	if runNats && cfg.Scenarios["pubsub-throughput"] {
		env.Method += " The native Core NATS throughput subscriber has unlimited pending messages and verifies each payload before timing ends."
	}
	var results []ScenarioResult

	if runTS && cfg.MatchLeaders {
		fmt.Fprintln(os.Stderr, "Use a disposable TerraScale database. The benchmark retains queues and messages after verification.")
		results = append(results, RunTerraScaleSuite(cfg, pf)...)
	}

	if runNats {
		managed, err := StartManagedNats(cfg)
		if err != nil {
			fmt.Fprintf(os.Stderr, "error starting NATS: %v\n", err)
			os.Exit(1)
		}
		env.NatsVersion = managed.Version
		env.NatsStoreDir = managed.StoreDir
		env.NatsReplicas = cfg.NatsReplicas
		if cfg.NatsURL == "" {
			env.NatsSyncAlways = &cfg.NatsSyncAlways
		}
		natsResults := RunNatsSuite(cfg, pf, managed)
		managed.Stop()
		results = append(results, natsResults...)
	}

	if runTS && !cfg.MatchLeaders {
		fmt.Fprintln(os.Stderr, "Use a disposable TerraScale database. The benchmark retains queues and messages after verification.")
		tsResults := RunTerraScaleSuite(cfg, pf)
		results = append(results, tsResults...)
	}

	comparison := buildComparison(results, cfg.CrossRegion)
	report := BenchReport{
		Environment: env,
		Results:     results,
		Comparison:  comparison,
	}

	printReport(report)

	if cfg.JSONOut != "" {
		data, err := json.MarshalIndent(report, "", "  ")
		if err != nil {
			fmt.Fprintf(os.Stderr, "error encoding json report: %v\n", err)
			os.Exit(1)
		}
		if err := os.WriteFile(cfg.JSONOut, append(data, '\n'), 0o644); err != nil {
			fmt.Fprintf(os.Stderr, "error writing json report: %v\n", err)
			os.Exit(1)
		}
		fmt.Printf("\nJSON report written to %s\n", cfg.JSONOut)
	}

	failed := false
	for _, r := range results {
		if r.Error != "" || !r.Verified {
			failed = true
		}
	}
	if failed {
		os.Exit(1)
	}
}

func buildComparison(results []ScenarioResult, crossRegion bool) []ComparisonRow {
	natsBySc := make(map[string]ScenarioResult)
	tsBySc := make(map[string]ScenarioResult)
	for _, r := range results {
		if r.Error != "" || !r.Verified {
			continue
		}
		if r.Target == "nats" {
			natsBySc[r.Scenario] = r
		} else if r.Target == "terrascale" {
			tsBySc[r.Scenario] = r
		}
	}
	var rows []ComparisonRow
	for _, sc := range allScenarioNames {
		nr, okN := natsBySc[sc]
		tr, okT := tsBySc[sc]
		if !okN || !okT {
			continue
		}
		row := ComparisonRow{
			Scenario:     sc,
			TSMsgsPerSec: tr.MsgsPerSec,
			NatsMsgsPerS: nr.MsgsPerSec,
			TSP50Ms:      tr.LatencyMs.P50,
			NatsP50Ms:    nr.LatencyMs.P50,
			TSP99Ms:      tr.LatencyMs.P99,
			NatsP99Ms:    nr.LatencyMs.P99,
		}
		row.Caveat = comparisonCaveat(sc, crossRegion)
		if nr.MsgsPerSec > 0 {
			row.ThrRatioTSVsN = tr.MsgsPerSec / nr.MsgsPerSec
		}
		if nr.LatencyMs.P50 > 0 {
			row.P50RatioTSVsN = tr.LatencyMs.P50 / nr.LatencyMs.P50
		}
		if nr.LatencyMs.P99 > 0 {
			row.P99RatioTSVsN = tr.LatencyMs.P99 / nr.LatencyMs.P99
		}
		rows = append(rows, row)
	}
	return rows
}

func comparisonCaveat(scenario string, crossRegion bool) string {
	if crossRegion {
		return "Not like for like: Core NATS fire-and-forget between two brokers vs TerraScale WebSocket channels between two APIs relayed through the same two brokers. Both cross the same delayed route once per message."
	}
	switch scenario {
	case "durable-e2e-roundtrip":
		return "Same cycle on both: send, receive, ack. TerraScale also commits to its database in each phase, and any JetStream dispatch happens inside its receive phase."
	case "pubsub-latency", "pubsub-throughput":
		return "Not like for like: Core NATS fire-and-forget vs TerraScale WebSocket channels through one server. Single host, no delayed route crossed."
	default:
		return "Not like for like: TerraScale confirms a local database commit and dispatches to JetStream later; NATS confirms the replicated JetStream write."
	}
}

func formatLat(v float64) string {
	if v == 0 {
		return "-"
	}
	return fmt.Sprintf("%.3f", v)
}

func printReport(report BenchReport) {
	e := report.Environment
	fmt.Printf("Messaging Benchmark (%s) run=%s\n", e.TimestampUTC, e.RunID)
	fmt.Printf("Host: %s/%s cpus=%d %s | payload=%dB batch=%d conc=%d batchConc=%d httpGzip=%v\n",
		e.GOOS, e.GOARCH, e.NumCPU, e.GoVersion, e.PayloadBytes, e.BatchSize, e.Concurrency, e.BatchConc, e.HTTPCompression)
	if e.NatsVersion != "" {
		fmt.Printf("NATS: %s replicas=%d store=%s\n", e.NatsVersion, e.NatsReplicas, e.NatsStoreDir)
	}
	if e.TSBaseURL != "" {
		fmt.Printf("TerraScale: %s\n", e.TSBaseURL)
	}
	if e.TSSubBaseURL != "" {
		fmt.Printf("TerraScale subscriber: %s\n", e.TSSubBaseURL)
	}
	if e.Scope != "" {
		fmt.Println(e.Scope)
	}
	if e.BrokerCPUs != "" {
		fmt.Printf("Brokers use logical CPUs %s in order. Each TerraScale API shares its local broker's CPU. Clients and relays keep their original affinity.\n", e.BrokerCPUs)
	}
	if e.ChannelLimits != "" {
		fmt.Printf("TerraScale channel limits raised for benchmarking: %s\n", e.ChannelLimits)
	}
	if e.Placement != "" {
		fmt.Println(e.Placement)
	}
	fmt.Println()

	fmt.Println(e.Method)
	tw := tabwriter.NewWriter(os.Stdout, 0, 0, 2, ' ', 0)
	fmt.Fprintln(tw, "SCENARIO\tTARGET\tDURABILITY\tCONC\tBATCH\tMSGS\tMSGS/S\tOPS/S\tMiB/S\tP50(ms)\tP95(ms)\tP99(ms)\tMAX(ms)\tVERIFY")
	for _, r := range report.Results {
		if r.Error != "" {
			fmt.Fprintf(tw, "%s\t%s\t%s\t%d\t%d\t%d\tERR\tERR\tERR\t-\t-\t-\t-\tFAIL: %s\n",
				r.Scenario, r.Target, r.Durability, r.Concurrency, r.BatchSize, r.Messages, r.Error)
			continue
		}
		verifyStr := "OK"
		if !r.Verified {
			verifyStr = "FAIL"
		}
		fmt.Fprintf(tw, "%s\t%s\t%s\t%d\t%d\t%d\t%.0f\t%.0f\t%.2f\t%s\t%s\t%s\t%s\t%s (%s)\n",
			r.Scenario, r.Target, r.Durability, r.Concurrency, r.BatchSize, r.Messages,
			r.MsgsPerSec, r.OpsPerSec, r.PayloadMBPerSec,
			formatLat(r.LatencyMs.P50), formatLat(r.LatencyMs.P95), formatLat(r.LatencyMs.P99), formatLat(r.LatencyMs.Max),
			verifyStr, r.VerifyDetail)
	}
	_ = tw.Flush()

	if len(report.Comparison) > 0 {
		fmt.Println("\nHead-to-Head (TerraScale vs NATS)")
		cw := tabwriter.NewWriter(os.Stdout, 0, 0, 2, ' ', 0)
		fmt.Fprintln(cw, "SCENARIO\tTS MSGS/S\tNATS MSGS/S\tTHR(TS/NATS)\tTS P50(ms)\tNATS P50(ms)\tP50(TS/NATS)\tTS P99(ms)\tNATS P99(ms)\tP99(TS/NATS)")
		for _, c := range report.Comparison {
			p50Ratio := "-"
			if c.P50RatioTSVsN > 0 {
				p50Ratio = fmt.Sprintf("%.2fx", c.P50RatioTSVsN)
			}
			p99Ratio := "-"
			if c.P99RatioTSVsN > 0 {
				p99Ratio = fmt.Sprintf("%.2fx", c.P99RatioTSVsN)
			}
			fmt.Fprintf(cw, "%s\t%.0f\t%.0f\t%.2fx\t%s\t%s\t%s\t%s\t%s\t%s\n",
				c.Scenario, c.TSMsgsPerSec, c.NatsMsgsPerS, c.ThrRatioTSVsN,
				formatLat(c.TSP50Ms), formatLat(c.NatsP50Ms), p50Ratio,
				formatLat(c.TSP99Ms), formatLat(c.NatsP99Ms), p99Ratio)
		}
		_ = cw.Flush()
		fmt.Println()
		for _, c := range report.Comparison {
			fmt.Printf("%s: %s\n", c.Scenario, c.Caveat)
		}
	}

	pw := tabwriter.NewWriter(os.Stdout, 0, 0, 2, ' ', 0)
	header := false
	for _, r := range report.Results {
		if len(r.PhasesMs) == 0 || r.Error != "" {
			continue
		}
		if !header {
			header = true
			fmt.Println("\nPer-phase latency (ms)")
			fmt.Fprintln(pw, "SCENARIO\tTARGET\tPHASE\tP50\tP95\tP99")
		}
		for _, p := range r.PhasesMs {
			fmt.Fprintf(pw, "%s\t%s\t%s\t%s\t%s\t%s\n", r.Scenario, r.Target, p.Phase, formatLat(p.P50), formatLat(p.P95), formatLat(p.P99))
		}
	}
	_ = pw.Flush()
}
