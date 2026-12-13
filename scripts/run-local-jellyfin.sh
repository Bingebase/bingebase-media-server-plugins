#!/usr/bin/env bash
# Runs a throwaway Jellyfin server with this plugin installed, bound to 127.0.0.1 only.
#
#   scripts/run-local-jellyfin.sh <extracted jellyfin folder> <root folder for its data> [port]
#
# Everything the server writes (config, data, cache, logs) goes under <root>; nothing touches a
# real Jellyfin install. Auto-discovery and UPnP are off, so it does not answer on the LAN. Stop it
# with Ctrl-C (or kill the PID it prints). Default port 18096. Set JELLYFIN_FFMPEG to an ffmpeg
# binary when the library holds test videos.
set -euo pipefail
JELLYFIN_HOME="${1:?extracted jellyfin folder (the one holding the jellyfin binary)}"
ROOT="${2:?root folder for the server data}"
PORT="${3:-18096}"
cd "$(dirname "$0")/.."

./scripts/build.sh >/dev/null
VERSION=$(sed -n 's:.*<BingebasePluginVersion>\(.*\)</BingebasePluginVersion>.*:\1:p' Directory.Build.props)

mkdir -p "$ROOT"/{config,data/plugins,cache,log}
rm -rf "$ROOT/data/plugins/Bingebase_"*
cp -R "artifacts/jellyfin/Bingebase_${VERSION}" "$ROOT/data/plugins/"

if [ ! -f "$ROOT/config/network.xml" ]; then
  cat > "$ROOT/config/network.xml" <<XML
<?xml version="1.0" encoding="utf-8"?>
<NetworkConfiguration xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <InternalHttpPort>${PORT}</InternalHttpPort>
  <PublicHttpPort>${PORT}</PublicHttpPort>
  <EnableHttps>false</EnableHttps>
  <EnableIPv6>false</EnableIPv6>
  <EnableUPnP>false</EnableUPnP>
  <AutoDiscovery>false</AutoDiscovery>
  <EnableRemoteAccess>false</EnableRemoteAccess>
  <LocalNetworkAddresses>
    <string>127.0.0.1</string>
  </LocalNetworkAddresses>
</NetworkConfiguration>
XML
fi

# JELLYFIN_FFMPEG (optional): an ffmpeg binary, so the server can probe test videos.
FFMPEG_ARGS=()
if [ -n "${JELLYFIN_FFMPEG:-}" ]; then FFMPEG_ARGS=(--ffmpeg "$JELLYFIN_FFMPEG"); fi

exec "$JELLYFIN_HOME/jellyfin" ${FFMPEG_ARGS[@]+"${FFMPEG_ARGS[@]}"} \
  --datadir "$ROOT/data" \
  --configdir "$ROOT/config" \
  --cachedir "$ROOT/cache" \
  --logdir "$ROOT/log" \
  --webdir "$JELLYFIN_HOME/jellyfin-web" \
  --nonetchange
