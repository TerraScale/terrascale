module {{APP_NAME}}

go 1.26

require github.com/TerraScale/terrascale/sdk/guest-go v0.0.0

replace github.com/TerraScale/terrascale/sdk/guest-go => ./deps/terrascale-guest
