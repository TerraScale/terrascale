.PHONY: dev local local-image build verify e2e sdk-build tear tear-engine

dev:
	dotnet run --project src/TerraScale.Server/TerraScale.Server.csproj

local:
	@./scripts/local-server.sh $(ARGS)

local-image:
	docker build --load --target local --tag terrascale-local .

build:
	dotnet build TerraScale.slnx -c Release
	@if [ -d sdk/dotnet ] || [ -d sdk/ts ]; then $(MAKE) --no-print-directory sdk-build; fi

verify:
	./scripts/verify.sh

e2e:
	./scripts/verify.sh --e2e

tear:
	cd tools/tear && bun install --frozen-lockfile && bun run tear:all

tear-engine:
	cd tools/tear && bun install --frozen-lockfile && bun run tear:engine $(TEAR_ARGS)

sdk-build:
	@for project in $$(find sdk/dotnet \( -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print 2>/dev/null | sort); do dotnet build "$$project" -c Release || exit 1; done
	@if [ -f sdk/ts/package.json ]; then cd sdk/ts && npm install && npm run build; fi
