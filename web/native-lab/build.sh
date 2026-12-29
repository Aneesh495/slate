#!/bin/sh
set -eu
cd "$(dirname "$0")"
dotnet run --project check/SlateNativeCheck.csproj -c Release
dotnet publish browser/SlateBrowser.csproj -c Release -o "$PWD/published"
runtime="$(find published -type f -name dotnet.js | head -n 1)"
test -n "$runtime"
site_root="$(dirname "$(dirname "$runtime")")"
test "$(basename "$(dirname "$runtime")")" = "_framework"
rm -rf site
mkdir site
cp -R "$site_root"/. site/
cp browser/wwwroot/index.html browser/wwwroot/style.css browser/wwwroot/main.js site/
touch site/.nojekyll
printf '{"commit":"%s"}\n' "$(git rev-parse HEAD)" > site/source.json
