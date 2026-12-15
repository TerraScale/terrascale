module terrascale/benchmarks/messaging

go 1.26.0

require (
	github.com/TerraScale/terrascale/sdk/go v0.0.0
	github.com/gorilla/websocket v1.5.3
	github.com/nats-io/nats.go v1.54.0
)

require (
	github.com/klauspost/compress v1.20.0
	github.com/nats-io/nkeys v0.4.16
	github.com/nats-io/nuid v1.0.1
	golang.org/x/crypto v0.57.0
	golang.org/x/sys v0.48.0
)

replace github.com/TerraScale/terrascale/sdk/go => ../../sdk/go
