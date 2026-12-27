#!/usr/bin/env bash
set -euo pipefail
dotnet publish src/ToDoWizard.Web -c Release --no-restore -p:ContinuousIntegrationBuild=true
cp -r src/ToDoWizard.Web/bin/Release/net11.0/publish/wwwroot .ci-publish/site
