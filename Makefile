PREFIX ?= $(HOME)/.local
BINDIR := $(PREFIX)/bin
BIN    := dist/dg

.PHONY: all build install uninstall test bench clean

all: build

build:
	dotnet publish -c Release -o dist --nologo -v q $(PUBLISH_FLAGS)

install: build
	mkdir -p "$(BINDIR)"
	install -m 755 $(BIN) "$(BINDIR)/dg"
	@echo "Installed $(BINDIR)/dg"
	@case ":$$PATH:" in *":$(BINDIR):"*) ;; *) echo "Note: $(BINDIR) is not on your PATH" ;; esac

uninstall:
	rm -f "$(BINDIR)/dg"
	@echo "Removed $(BINDIR)/dg"

test: build
	python3 tests/compare.py

bench: build
	bench/setup.sh
	python3 bench/bench.py

clean:
	rm -rf bin obj dist
