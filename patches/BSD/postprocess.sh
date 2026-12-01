#!/usr/bin/env bash
# BSD post-build fixup for Steamworks.NET.
#
# Usage: postprocess.sh <build output directory>
#
# The Steamworks.NET.AnyCPU package selects its loadable assembly by RID, which
# does not match BSD, so adjust the copy in the build output (never the NuGet cache).

set -euo pipefail

out_dir="${1:?usage: postprocess.sh <output directory>}"
libs="$out_dir/Libraries"

shopt -s nullglob

# Steamworks.NET: deps.json points at lib/net8.0, but that is a reference
# assembly. BSD does not match the "linux" RID, so put the loadable assembly
# where deps.json looks.
for src in "$libs"/steamworks.net.anycpu/*/runtimes/linux/lib/net8.0/Steamworks.NET.dll; do
	[ -f "$src" ] || continue
	dest="${src%/runtimes/linux/lib/net8.0/Steamworks.NET.dll}/lib/net8.0/Steamworks.NET.dll"
	if [ -f "$dest" ]; then
		cp -f "$src" "$dest"
		echo "Replaced Steamworks.NET reference assembly: $dest"
	fi
done
