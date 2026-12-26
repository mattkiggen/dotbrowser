CONFIG ?= Release
PREFIX ?= $(HOME)/.local/bin
HOST ?= 127.0.0.1
PORT ?= 9222
WD_PORT ?= 4444

UNAME_S := $(shell uname -s)
UNAME_M := $(shell uname -m)

ifeq ($(UNAME_S),Darwin)
  RID_OS := osx
else ifeq ($(UNAME_S),Linux)
  RID_OS := linux
else
  RID_OS := $(shell echo $(UNAME_S) | tr '[:upper:]' '[:lower:]')
endif

ifeq ($(UNAME_M),arm64)
  RID_ARCH := arm64
else ifeq ($(UNAME_M),aarch64)
  RID_ARCH := arm64
else ifeq ($(UNAME_M),x86_64)
  RID_ARCH := x64
else
  RID_ARCH := $(UNAME_M)
endif

RID ?= $(RID_OS)-$(RID_ARCH)

SLN := DotBrowser.slnx
CLI_PROJ := src/DotBrowser/DotBrowser.csproj
TEST_PROJ := tests/DotBrowser.Tests/DotBrowser.Tests.csproj
BIN := src/DotBrowser/bin/$(CONFIG)/net11.0/$(RID)/publish/dotbrowser

.DEFAULT_GOAL := help
.PHONY: help build test publish aot install uninstall serve serve-cdp serve-wd mcp smoke clean

help:
	@echo "DotBrowser Makefile targets:"
	@echo "  build       Build the solution (CONFIG=$(CONFIG))"
	@echo "  test        Run xUnit test suite"
	@echo "  publish     Publish NativeAOT binary (RID=$(RID))"
	@echo "  aot         Alias for publish"
	@echo "  install     Publish and install dotbrowser to $(PREFIX)"
	@echo "  uninstall   Remove $(PREFIX)/dotbrowser"
	@echo "  serve       Run CDP + WebDriver servers ($(HOST):$(PORT), $(WD_PORT))"
	@echo "  serve-cdp   Run CDP server ($(HOST):$(PORT))"
	@echo "  serve-wd    Run WebDriver server ($(HOST):$(WD_PORT))"
	@echo "  mcp         Run MCP stdio server"
	@echo "  smoke       Smoke-test the published NativeAOT binary"
	@echo "  clean       Clean build artifacts"
	@echo ""
	@echo "Overrides: CONFIG=Debug|Release  RID=osx-arm64|osx-x64|linux-arm64|linux-x64  PREFIX=...  HOST=...  PORT=...  WD_PORT=..."

build:
	dotnet build $(SLN) -c $(CONFIG)

test:
	dotnet test $(TEST_PROJ) -c $(CONFIG)

publish:
	dotnet publish $(CLI_PROJ) -c $(CONFIG) -r $(RID)
	ls -lh $(BIN)

aot: publish

$(BIN):
	$(MAKE) publish

install: publish
	mkdir -p $(PREFIX)
	install -m 755 $(BIN) $(PREFIX)/dotbrowser

uninstall:
	rm -f $(PREFIX)/dotbrowser

serve: $(BIN)
	$(BIN) serve --cdp --webdriver --host $(HOST) --port $(PORT) --wd-port $(WD_PORT)

serve-cdp: $(BIN)
	$(BIN) serve --cdp --host $(HOST) --port $(PORT)

serve-wd: $(BIN)
	$(BIN) serve --webdriver --host $(HOST) --wd-port $(WD_PORT)

mcp: $(BIN)
	$(BIN) mcp

smoke: $(BIN)
	$(BIN) --version
	$(BIN) eval "data:text/html,<h1>Hi</h1>" "document.querySelector('h1').textContent"

clean:
	dotnet clean $(SLN) -c $(CONFIG)
	rm -rf src/*/bin src/*/obj tests/*/bin tests/*/obj
