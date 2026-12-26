# Local development of the hosted stack (dev/README.md): Keycloak with the production realm, the control plane,
# stripe-mock with stripe-state, Mailpit, the stub model and the six apps in containers,
# with one app or the account center (DEV_APP) on the host instead for hot reload. APPS runs fewer of the apps.
#
#   make up [DEV_APP=arxtic|biostox|chaox|caxadia|ayrport|xygnal|accounts] [APPS="arxtic ayrport"]
#                                 build and start the stack (without DEV_APP's containers)
#   make seed                     development accounts, the team Acme, plans and credit
#   make host-api DEV_APP=...     DEV_APP's API with dotnet watch (or: eval "$(make -s host-env ...)")
#   make host-spa DEV_APP=...     DEV_APP's SPA with ng serve
#   make host-collab DEV_APP=arxtic   Arxtic's collab service from its checkout
#   make urls                     every URL and login (apps, sign-in, Mailpit, services)
#   make packages                 get the shared packages (make up does it too)
#   make logs [SERVICE=...]   make ps   make down   make reset   make clone-siblings
#
# Works with the GNU Make 3.81 that macOS ships.

SHELL := /bin/bash
.DEFAULT_GOAL := help

DEV_DIR := $(patsubst %/,%,$(dir $(abspath $(lastword $(MAKEFILE_LIST)))))
REPO_DIR := $(abspath $(DEV_DIR)/..)
# Where the apps' checkouts are: next to this repository.
REPOS_DIR ?= $(abspath $(REPO_DIR)/..)

# Ports and host URLs from dev.env; the environment and the command line win.
DEV_ENV_VARS := $(shell sed -n 's/^\([A-Z0-9_]*\)=.*/\1/p' '$(DEV_DIR)/dev.env')
$(foreach v,$(DEV_ENV_VARS),$(eval $(v) ?= $(shell sed -n 's/^$(v)=//p' '$(DEV_DIR)/dev.env')))
export $(DEV_ENV_VARS)

ALL_APPS := arxtic biostox chaox caxadia ayrport xygnal
# The apps to run. Name fewer to build and start less: the others' checkouts aren't needed then.
APPS ?= $(ALL_APPS)
# Apps wired to the local stub model or Gemini. This stack leaves Caxadia Chat and Xygnal's research off.
AI_APPS := arxtic biostox chaox
# What can run on the host instead of its containers: an app, or the account center and its API.
HOST_APPS := $(ALL_APPS) accounts
UPPER_arxtic := ARXTIC
UPPER_biostox := BIOSTOX
UPPER_chaox := CHAOX
UPPER_caxadia := CAXADIA
UPPER_ayrport := AYRPORT
UPPER_xygnal := XYGNAL
UPPER_accounts := ACCOUNTS
NAME_arxtic := Arxtic
NAME_biostox := Biostox
NAME_chaox := Chaox
NAME_caxadia := Caxadia
NAME_ayrport := Ayrport
NAME_xygnal := Xygnal
NAME_accounts := Account center
SERVICES_arxtic := arxtic-backend arxtic-worker arxtic-collab arxtic-frontend
SERVICES_biostox := biostox-backend biostox-worker biostox-frontend
SERVICES_chaox := chaox-backend chaox-frontend
SERVICES_caxadia := caxadia-backend caxadia-frontend
SERVICES_ayrport := ayrport-backend ayrport-frontend
SERVICES_xygnal := xygnal-backend xygnal-frontend
SERVICES_accounts := accounts-api accounts-web

export ARXTIC_DIR ?= $(REPOS_DIR)/arxtic
export BIOSTOX_DIR ?= $(REPOS_DIR)/biostox
export CHAOX_DIR ?= $(REPOS_DIR)/chaox
export CAXADIA_DIR ?= $(REPOS_DIR)/caxadia
export AYRPORT_DIR ?= $(REPOS_DIR)/ayrport
export XYGNAL_DIR ?= $(REPOS_DIR)/xygnal
# The public websites (jagveer.com and the six product sites) are in a repository that isn't open source. They run, in
# containers (profile sites), only when it is checked out here.
export MARKETING_DIR ?= $(REPOS_DIR)/marketing
SITES := $(if $(wildcard $(MARKETING_DIR)),sites)
ACCOUNTS_DIR := $(REPO_DIR)

DEV_APP ?=
export DEV_APP
ifneq ($(DEV_APP),)
ifeq ($(filter $(DEV_APP),$(HOST_APPS)),)
$(error DEV_APP must be one of: $(HOST_APPS))
endif
APP_DIR := $($(UPPER_$(DEV_APP))_DIR)
endif
ifneq ($(filter-out $(ALL_APPS),$(APPS)),)
$(error APPS may only name: $(ALL_APPS))
endif
# The apps in this stack, in containers (APPS) or on the host (DEV_APP).
STACK_APPS := $(filter $(APPS) $(DEV_APP),$(ALL_APPS))

# What runs in containers, as compose profiles (dev/overlay.yaml): APPS and the account center without DEV_APP, what
# an app needs even when it runs on the host (<app>-tools), and the sites when they are there.
comma := ,
empty :=
space := $(empty) $(empty)
PROFILES := $(subst $(space),$(comma),$(strip $(filter-out $(DEV_APP),$(APPS) accounts) $(addsuffix -tools,$(STACK_APPS)) $(SITES)))

# With Chaox on the host, its cloudrunner calls back to it there.
ifeq ($(DEV_APP),chaox)
export CHAOX_CALLBACK_BASE_URL := http://host.docker.internal:$(HOST_API_PORT)
else
export CHAOX_CALLBACK_BASE_URL :=
endif

# With the account center on the host, the apps send usage to its API there and link to its SPA.
ifeq ($(DEV_APP),accounts)
export DEV_CONTROL_PLANE_URL := http://host.docker.internal:$(HOST_ACCOUNTS_API_PORT)
export ACCOUNT_CENTER_URL := http://localhost:$(HOST_SPA_PORT)
else
export DEV_CONTROL_PLANE_URL :=
export ACCOUNT_CENTER_URL :=
endif

# Real AI: with GEMINI_API_KEY in your environment, the apps in REAL_AI use Gemini instead of the stub model.
# <APP>_AI_PROVIDER, _BASE_URL, _MODEL and _API_KEY set one app's provider yourself (they win). Keys stay in the
# environment: nothing here writes or prints them.
GEMINI_MODEL ?= gemini-3.5-flash-lite
REAL_AI ?= $(AI_APPS)
export GEMINI_MODEL REAL_AI
define gemini-for
$(1)_AI_PROVIDER ?= gemini
$(1)_AI_MODEL ?= $$(GEMINI_MODEL)
$(1)_AI_API_KEY ?= $$(GEMINI_API_KEY)
endef
ifneq ($(GEMINI_API_KEY),)
$(foreach app,$(filter $(AI_APPS),$(REAL_AI)),$(eval $(call gemini-for,$(UPPER_$(app)))))
endif
export $(foreach app,$(AI_APPS),$(UPPER_$(app))_AI_PROVIDER $(UPPER_$(app))_AI_BASE_URL $(UPPER_$(app))_AI_MODEL $(UPPER_$(app))_AI_API_KEY)

COMPOSE := docker compose -f '$(DEV_DIR)/compose.yaml'
# Every service, whatever DEV_APP is (for down, logs and ps).
COMPOSE_ALL := COMPOSE_PROFILES='*' $(COMPOSE)
# The frontend builds' login for the private registry of the shared packages (make packages writes it).
export NPMRC ?= $(HOME)/.npmrc
PACKAGES := python3 -I '$(REPO_DIR)/cloudbuild/packages.py'
STACK_DIRS := $(foreach app,$(STACK_APPS),$($(UPPER_$(app))_DIR)) $(if $(SITES),$(MARKETING_DIR))

.PHONY: help packages up down reset logs ps seed urls host-env host-api host-spa host-collab clone-siblings checkouts need-dev-app config site-docs

help:
	@sed -n '1,15p' '$(DEV_DIR)/Makefile' | sed 's/^# \{0,1\}//'

checkouts:
	@for dir in $(foreach dir,$(STACK_DIRS),'$(dir)'); do \
	  if [ ! -d "$$dir" ]; then \
	    echo "No checkout at $$dir: run make clone-siblings, or set REPOS_DIR (or <APP>_DIR)." >&2; \
	    exit 1; \
	  fi; \
	done

need-dev-app:
	@if [ -z '$(DEV_APP)' ]; then echo 'Set DEV_APP to one of: $(HOST_APPS).' >&2; exit 1; fi

# The product sites' docs, at each site's docs-version tag, into the marketing checkout (git-ignored). It reads
# DOCS_REPO_TOKEN or `gh auth token`; without either, or offline, the sites build a placeholder docs page.
site-docs: checkouts
	@cd '$(MARKETING_DIR)' && node scripts/fetch-docs.mjs $(ALL_APPS) || \
	  echo 'Warning: the product docs could not be fetched; the sites keep what they had, or a placeholder.' >&2

# The shared packages every checkout locks (cloudbuild/packages.py): the npm login lasts an hour.
packages: checkouts
	@$(PACKAGES) '$(REPO_DIR)' $(foreach dir,$(STACK_DIRS),'$(dir)')

up: checkouts packages $(if $(SITES),site-docs)
ifneq ($(DEV_APP),)
	@$(COMPOSE_ALL) rm --stop --force $(SERVICES_$(DEV_APP)) >/dev/null 2>&1 || true
endif
	COMPOSE_PROFILES='$(PROFILES)' $(COMPOSE) up -d --build --wait --wait-timeout 1800
	@$(MAKE) --no-print-directory urls

# Everything that runs, with its URL and login (dev/README.md, "What's running", is the same list).
urls:
	@echo
	@echo 'The development stack (project saas-dev) is up.'
	@echo
ifneq ($(SITES),)
	@echo 'Websites'
	@echo '  jagveer.com          http://localhost:$(SITE_JAGVEER_PORT)'
	@echo '  chaox.io             http://localhost:$(SITE_CHAOX_PORT)'
	@echo '  arxtic.ai            http://localhost:$(SITE_ARXTIC_PORT)'
	@echo '  biostox.ai           http://localhost:$(SITE_BIOSTOX_PORT)'
	@echo '  caxadia.com          http://localhost:$(SITE_CAXADIA_PORT)'
	@echo '  ayrport.com          http://localhost:$(SITE_AYRPORT_PORT)'
	@echo '  xygnal.ai            http://localhost:$(SITE_XYGNAL_PORT)'
endif
	@echo 'Apps'
	@printf '  %-20s %s\n' $(foreach app,$(STACK_APPS) accounts,'$(NAME_$(app))' \
	  'http://localhost:$(if $(filter $(app),$(DEV_APP)),$(HOST_SPA_PORT) (on the host: make host-api and make host-spa),$($(UPPER_$(app))_PORT))')
	@echo 'Sign-in and email'
	@echo '  Jagveer account      http://localhost:$(KEYCLOAK_PORT)/realms/jagveer/account (Keycloak, the login.jagveer.com realm)'
	@echo '  Keycloak admin       http://localhost:$(KEYCLOAK_PORT)/admin/ (admin / admin)'
	@echo '  Mailpit              http://localhost:$(MAILPIT_PORT) (every email; SMTP on localhost:$(MAILPIT_SMTP_PORT))'
	@echo 'Services'
	@if [ '$(DEV_APP)' = accounts ]; then \
	  echo '  Control plane API    http://localhost:$(HOST_ACCOUNTS_API_PORT) (on the host; /v1: usage, workspace service and entitlement APIs)'; \
	else \
	  echo '  Control plane API    http://localhost:$(ACCOUNTS_API_PORT) (/v1: the usage, workspace service and entitlement APIs)'; \
	fi
	@echo '  stripe-state         http://localhost:$(STRIPE_PORT)/_e2e/state (Stripe in development)'
	@echo '  MinIO                http://localhost:$(MINIO_PORT) (Chaox storage; minioadmin / minioadmin)'
	@echo '  Stub model           http://localhost:$(MODEL_PORT)/_calls (every Biostox and Chaox AI call)'
	@echo '  Arxtic stub model    http://localhost:$(ARXTIC_MODEL_PORT)/_calls (every Arxtic AI call)'
	@echo '  Chaox cloudrunner    http://localhost:$(CHAOX_CLOUDRUNNER_PORT) (checks and server runs)'
	@echo '  PostgreSQL           localhost:$(POSTGRES_PORT) (postgres / postgres; one database per service, Caxadia media too)'
	@echo 'Accounts (after make seed)'
	@echo '  alice@example.com / dev-password-alice (Owner of team Acme), bob@example.com / dev-password-bob (Member),'
	@echo '  carol@example.com / dev-password-carol (Viewer). dev/README.md has the rest.'

down:
	$(COMPOSE_ALL) down

reset:
	$(COMPOSE_ALL) down --volumes --remove-orphans

logs:
	$(COMPOSE_ALL) logs --follow --tail=200 $(SERVICE)

ps:
	$(COMPOSE_ALL) ps

# The resolved compose file, for debugging. It shows the containers' environment, AI keys included.
config: checkouts
	COMPOSE_PROFILES='$(PROFILES)' $(COMPOSE) config

seed:
	@node '$(DEV_DIR)/seed.mjs'

host-env: need-dev-app
	@node '$(DEV_DIR)/host-env.mjs' '$(DEV_APP)'

# The API with hot reload (dotnet watch restarts it on edits hot reload can't apply).
host-api: need-dev-app checkouts
	cd '$(APP_DIR)/backend' && eval "$$(node '$(DEV_DIR)/host-env.mjs' '$(DEV_APP)')" && \
	  DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1 dotnet watch --project $(if $(filter accounts,$(DEV_APP)),Accounts,$(NAME_$(DEV_APP))).Api $(if $(filter ayrport,$(DEV_APP)),--no-launch-profile)

# The first run gets the shared packages. ng serve itself, not npm start: Caxadia's start script fixes its own port (4205).
host-spa: need-dev-app checkouts
	cd '$(APP_DIR)/spa/$(DEV_APP)' && { [ -d node_modules ] || { $(PACKAGES) '$(APP_DIR)' && npm ci --no-audit --no-fund; }; } && \
	  NG_CLI_ANALYTICS=false ./node_modules/.bin/ng serve --port $(HOST_SPA_PORT)

# Arxtic's collab service from its checkout (CONTRIBUTING.md there), with the environment of make host-env: /collab on
# :8080, where the SPA's proxy.conf.json sends it, and its internal API on :8081, where the host API calls it. It
# builds doc-core first; after changing doc-core, run npm run doc-core:sync in collab/ (Arxtic's packages/doc-core).
host-collab: checkouts
	@if [ '$(DEV_APP)' != arxtic ]; then echo 'Only Arxtic has a collab service: make host-collab DEV_APP=arxtic.' >&2; exit 1; fi
	cd '$(ARXTIC_DIR)/packages/doc-core' && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && npm run build
	cd '$(ARXTIC_DIR)/collab' && { [ -d node_modules ] || npm ci --no-audit --no-fund; } && npm run build && \
	  eval "$$(node '$(DEV_DIR)/host-env.mjs' arxtic)" && npm start

clone-siblings:
	@for repo in $(ALL_APPS); do \
	  dir='$(REPOS_DIR)'/$$repo; \
	  if [ -d "$$dir" ]; then echo "$$repo: $$dir exists"; \
	  else gh repo clone jagveerllc/$$repo "$$dir" || exit 1; fi; \
	done
