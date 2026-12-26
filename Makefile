PREFIX ?= $(HOME)/.local
BINDIR := $(PREFIX)/bin
BIN    := dist/cg

.PHONY: all build install uninstall test bench clean

all: build

build:
	dotnet publish -c Release -o dist --nologo -v q $(PUBLISH_FLAGS)

install: build
	mkdir -p "$(BINDIR)"
	install -m 755 $(BIN) "$(BINDIR)/cg"
	@echo "Installed $(BINDIR)/cg"
	@case ":$$PATH:" in *":$(BINDIR):"*) ;; *) echo "Note: $(BINDIR) is not on your PATH" ;; esac

uninstall:
	rm -f "$(BINDIR)/cg"
	@echo "Removed $(BINDIR)/cg"

test: build
	python3 tests/compare.py

bench: build
	bench/setup.sh
	python3 bench/bench.py

clean:
	rm -rf bin obj dist
