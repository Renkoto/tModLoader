#!/usr/bin/env bash

# Get root folder
root_dir="$(dirname "$(pwd -P)")"

# Read uname into a variable used in various places
_uname=$(uname)
_arch=$(uname -m)

# Sourced from dotnet-install.sh
# Check if a program is present or not
machine_has() {
	command -v "$1" > /dev/null 2>&1
	return $?
}

file_download() {
	if machine_has "curl"; then
		curl -sLo "$1" "$2"
	elif machine_has "wget"; then
		wget -q -O "$1" "$2"
	else
		echo "Missing dependency: neither curl nor wget was found."
		return 1 # @TODO: Should hard fail?
	fi
	return 0
}

# Call a script setting its permission right for execution
run_script() {
	chmod a+x "$1"

	# LD_PRELOAD="" fixes error messages from steams library linking polluting the stdout of all programs(in tree) run by run_script
	LD_PRELOAD="" "$@"
}

# Returns true if the given shared library is an FNA3D build linked against SDL2.
# FNA 1.0 (Terraria 1.4.4) cannot use an SDL3-linked FNA3D, and some systems
# install an SDL3 build in the default library directory.
is_sdl2_fna3d() {
	[ -f "$1" ] || return 1
	ldd "$1" 2>/dev/null | grep -qi 'libSDL2'
}

# Prints the path to an FNA3D build linked against SDL2.
#
# The location is intentionally not hardcoded: an explicit override is honoured
# first, then pkg-config, LD_LIBRARY_PATH and common install prefixes (including
# one or two directory levels below them, so builds such as
# /usr/local/lib/<name>/lib/libFNA3D.so are found).
find_sdl2_fna3d() {
	local dirs=() dir candidate root seen=" "

	# Explicit override. Warn (but keep searching) if it is not an SDL2 build.
	if [ -n "${TMODLOADER_FNA3D_PATH:-}" ]; then
		if is_sdl2_fna3d "$TMODLOADER_FNA3D_PATH"; then
			printf '%s\n' "$TMODLOADER_FNA3D_PATH"
			return 0
		fi
		echo "Warning: TMODLOADER_FNA3D_PATH is not an SDL2-linked FNA3D: $TMODLOADER_FNA3D_PATH" >&2
	fi

	[ -n "${TMODLOADER_FNA3D_DIR:-}" ] && dirs+=("$TMODLOADER_FNA3D_DIR")

	if machine_has pkg-config; then
		dir="$(pkg-config --variable=libdir fna3d 2>/dev/null)"
		[ -n "$dir" ] && dirs+=("$dir")
	fi

	local old_ifs="$IFS"
	IFS=:
	for dir in ${LD_LIBRARY_PATH:-}; do
		[ -n "$dir" ] && dirs+=("$dir")
	done
	IFS="$old_ifs"

	dirs+=(/usr/local/lib /usr/lib /usr/lib64 /opt/local/lib)

	# Look a couple of levels below common prefixes without assuming a name.
	for root in /usr/local/lib /opt /opt/local/lib /usr/lib /usr/lib64; do
		[ -d "$root" ] || continue
		for candidate in "$root"/libFNA3D.so* "$root"/*/libFNA3D.so* "$root"/*/*/libFNA3D.so*; do
			[ -f "$candidate" ] && dirs+=("$(dirname "$candidate")")
		done
	done

	for dir in "${dirs[@]}"; do
		# Skip empty/duplicate directories.
		[ -n "$dir" ] || continue
		case "$seen" in *" $dir "*) continue ;; esac
		seen="$seen$dir "

		for candidate in "$dir"/libFNA3D.so "$dir"/libFNA3D.so.*; do
			[ -f "$candidate" ] || continue
			if is_sdl2_fna3d "$candidate"; then
				printf '%s\n' "$candidate"
				return 0
			fi
		done
	done

	return 1
}
