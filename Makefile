.PHONY: dev build verify e2e docs-build sdk-build

dev:
	dotnet run --project src/TerraScale.Server/TerraScale.Server.csproj

build:
	dotnet build TerraScale.slnx -c Release
	@if [ -d sdk/dotnet ] || [ -d sdk/ts ]; then $(MAKE) --no-print-directory sdk-build; fi

verify:
	./scripts/verify.sh

e2e:
	dotnet build src/TerraScale.Server/TerraScale.Server.csproj -c Release
	@if [ ! -d e2e/node_modules ]; then cd e2e && npm install; fi
	cd e2e && npm run e2e

docs-build:
	cd sites/docs && npm install && npm run build

sdk-build:
	@for project in $$(find sdk/dotnet \( -name bin -o -name obj \) -prune -o -type f -name '*.csproj' -print 2>/dev/null | sort); do dotnet build "$$project" -c Release || exit 1; done
	@if [ -f sdk/ts/package.json ]; then cd sdk/ts && npm install && npm run build; fi
