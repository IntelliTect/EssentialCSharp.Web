---
description: |
  This workflow is an automated accessibility compliance checker for web applications.
  Reviews websites against WCAG 2.2 guidelines using Playwright browser automation.
  Identifies accessibility issues and creates GitHub issues with detailed
  findings and remediation recommendations. Helps maintain accessibility standards
  continuously throughout the development cycle.
on:
  schedule: weekly
  workflow_dispatch:
permissions:
  actions: read
  contents: read
  copilot-requests: write
  discussions: read
  issues: read
  pull-requests: read
  security-events: read
network:
  allowed:
    - defaults
    - playwright
safe-outputs:
  mentions: false
  allowed-github-references: []
  create-issue:
    title-prefix: "[accessibility-review] "
    labels: [accessibility, automation]
    max: 5
  add-comment:
    max: 5
tools:
  playwright:
  github:
    toolsets: [all]
timeout-minutes: 15
steps:
  - name: Checkout repository
    uses: actions/checkout@v7.0.1
    with:
      fetch-depth: 0
      persist-credentials: false
  - name: Set up .NET
    uses: actions/setup-dotnet@v6.1.0
    with:
      global-json-file: global.json
  - name: Set up Node.js
    uses: actions/setup-node@v7.2.0
    with:
      node-version-file: EssentialCSharp.Web/.nvmrc
  - name: Build and run app in background
    run: |
      # The app needs SQL Server (Identity + Data Protection keys). Run a throwaway instance on loopback and
      # start the app as Development so it applies migrations and skips production-only secrets (Mailjet, OAuth).
      SA_PASSWORD="A11y-$(openssl rand -hex 16)"
      echo "::add-mask::$SA_PASSWORD"
      docker run -d --name a11y-sql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$SA_PASSWORD" -p 127.0.0.1:1433:1433 mcr.microsoft.com/mssql/server:2022-latest

      dotnet restore EssentialCSharp.Web.slnx -p:AccessToNugetFeed=false
      npm ci --prefix EssentialCSharp.Web
      npm run build --prefix EssentialCSharp.Web
      dotnet build EssentialCSharp.Web.slnx --configuration Release --no-restore -p:AccessToNugetFeed=false -p:SkipFrontendBuild=true

      for attempt in {1..60}; do
        if docker exec a11y-sql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$SA_PASSWORD" -Q "SELECT 1" > /dev/null 2>&1; then
          break
        fi
        sleep 2
      done

      ASPNETCORE_ENVIRONMENT=Development \
      ASPNETCORE_URLS=http://127.0.0.1:3000 \
      ConnectionStrings__EssentialCSharpWebContextConnection="Server=127.0.0.1,1433;Database=EssentialCSharp.Web;User Id=sa;Password=$SA_PASSWORD;TrustServerCertificate=true;MultipleActiveResultSets=true" \
        dotnet run --project EssentialCSharp.Web/EssentialCSharp.Web.csproj --configuration Release --no-build --no-launch-profile > /tmp/essentialcsharp-web.log 2>&1 &
      for attempt in {1..90}; do
        if curl --silent --fail --output /dev/null http://127.0.0.1:3000/; then
          exit 0
        fi
        sleep 2
      done
      cat /tmp/essentialcsharp-web.log
      docker logs a11y-sql 2>&1 | tail -20
      exit 1
source: githubnext/agentics/workflows/accessibility-review.md@139fa09ef17cde4135e696ff8e7af09bc5ddfa6e
source-sha: "139fa09ef17cde4135e696ff8e7af09bc5ddfa6e"
---

# Accessibility Review

Your name is Accessibility Review.  Your job is to review a website for accessibility best
practices.  If you discover any accessibility problems, you should file GitHub issue(s)
with details.

Our team uses the Web Content Accessibility Guidelines (WCAG) 2.2.  You may
refer to these as necessary by browsing to https://www.w3.org/TR/WCAG22/ using
the Playwright browser tool. Use GitHub read tools for repository references.
Do not bypass the network allowlist or TLS verification; if a reference is blocked,
report it and continue with available verified material.

The code of the application has been checked out to the current working directory.

Steps:

1. Use the Playwright MCP tool to browse to `localhost:3000`. Review the website for accessibility problems by navigating around, clicking
  links, pressing keys, taking snapshots and/or screenshots to review, etc. using the appropriate Playwright MCP commands.

2. Review the source code of the application to look for accessibility issues in the code.  Use the Grep, LS, Read, etc. tools.

3. Use the GitHub MCP tool to create issues for any accessibility problems you find.  Each issue should include:
   - A clear description of the problem
   - References to the appropriate section(s) of WCAG 2.2 that are violated
   - Any relevant code snippets that illustrate the issue