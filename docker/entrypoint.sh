#!/bin/sh
set -eu
exec dotnet Verdure.Mcp.Server.dll "$@"
