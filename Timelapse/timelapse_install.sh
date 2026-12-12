#!/bin/bash
# Timelapse installer for Linux (x64 and ARM64) with systemd.
#
#   ./timelapse_install.sh        interactive menu
#   ./timelapse_install.sh -i     install or update to the latest release
#   ./timelapse_install.sh -u     uninstall the service (keeps data)
#
# The release package is verified against the release's SHA256SUMS before anything is installed.
# The program goes to /opt/timelapse/, data (settings, logs, certificate) to /var/lib/timelapse/,
# and the service runs as the unprivileged "timelapse" user.

set -euo pipefail

GithubRepo="bp2008/timelapse"
InstallDir="/opt/timelapse"
Exe="$InstallDir/Timelapse"
WorkDir=""

# Removes the download folder on exit.  WorkDir is global because the EXIT trap runs after InstallApp has returned.
Cleanup () { if [ -n "$WorkDir" ]; then rm -rf -- "$WorkDir"; fi; }
trap Cleanup EXIT

die () { echo "ERROR: $*" >&2; exit 1; }

DetectArch () {
	case "$(uname -m)" in
		x86_64|amd64) echo "linux-x64" ;;
		aarch64|arm64) echo "linux-arm64" ;;
		*) die "Unsupported CPU architecture '$(uname -m)'. Builds are available for x86_64 and aarch64 (64-bit ARM)." ;;
	esac
}

InstallDotnetIfNotAlready () {
	if command -v dotnet &> /dev/null && dotnet --list-runtimes 2>/dev/null | grep -q 'Microsoft.NETCore.App 10\.'; then
		return
	fi
	echo "Installing the .NET 10 runtime from your distribution's packages..."
	[ -f /etc/os-release ] || die "Unknown Linux distribution. Install the .NET 10 runtime manually, then run this script again."
	# shellcheck disable=SC1091
	. /etc/os-release
	if [ "$ID" == "ubuntu" ] && [ "${VERSION_ID%.*}" -ge "22" ]; then
		sudo apt-get update
		if ! apt-cache show dotnet-runtime-10.0 &> /dev/null; then
			if [ "${VERSION_ID%.*}" -eq "22" ]; then
				echo "dotnet-runtime-10.0 is not in the default repositories; adding ppa:dotnet/backports"
				command -v add-apt-repository &> /dev/null || sudo apt-get install -y software-properties-common
				sudo add-apt-repository -y ppa:dotnet/backports
				sudo apt-get update
			else
				die "dotnet-runtime-10.0 was not found for this Ubuntu release. Install the .NET 10 runtime manually."
			fi
		fi
		sudo apt-get install -y dotnet-runtime-10.0
	elif [ "$ID" == "rhel" ] && [ "${VERSION_ID%.*}" -ge "8" ]; then
		sudo yum install -y dotnet-runtime-10.0
	elif [ "$ID" == "fedora" ]; then
		sudo dnf install -y dotnet-runtime-10.0
	elif [ "$ID" == "amzn" ] && [ "$VERSION_ID" != "2" ]; then
		sudo yum install -y dotnet-runtime-10.0
	else
		die "Automatic .NET installation is not supported on '$ID'. Install the .NET 10 runtime (https://learn.microsoft.com/dotnet/core/install/linux), then run this script again."
	fi
}

InstallApp () {
	command -v systemctl &> /dev/null || die "systemd is required."
	command -v sha256sum &> /dev/null || die "sha256sum is required."
	command -v curl &> /dev/null || die "curl is required."
	local rid package base
	rid="$(DetectArch)"
	package="Timelapse-$rid.tar.gz"

	echo "Step 1/3: .NET 10 runtime"
	InstallDotnetIfNotAlready

	echo "Step 2/3: Download the latest release ($package)"
	WorkDir="$(mktemp -d)"
	base="https://github.com/$GithubRepo/releases/latest/download"
	curl -fsSL --proto '=https' --tlsv1.2 -o "$WorkDir/$package" "$base/$package" || die "Download failed: $base/$package"
	curl -fsSL --proto '=https' --tlsv1.2 -o "$WorkDir/SHA256SUMS" "$base/SHA256SUMS" || die "Download failed: $base/SHA256SUMS"
	(cd "$WorkDir" && grep " $package\$" SHA256SUMS | sha256sum -c -) || die "Checksum verification failed. Nothing was installed."
	tar -xzf "$WorkDir/$package" -C "$WorkDir" Timelapse
	chmod 0755 "$WorkDir/Timelapse"

	echo "Step 3/3: Install and start the service"
	# The program copies itself to $InstallDir, creates the "timelapse" user and the hardened systemd unit, and (re)starts it.
	# This also prints the addresses and the initial admin credentials.
	sudo "$WorkDir/Timelapse" install
	echo
	echo "Useful commands:"
	echo "  sudo $Exe admin            admin console address and initial credentials"
	echo "  sudo $Exe resetpassword    set a new random admin password"
	echo "  sudo $Exe cmd              interactive service menu"
	echo "  journalctl -u timelapse    service output; logs are also in /var/lib/timelapse/Logs"
}

UninstallApp () {
	[ -x "$Exe" ] || die "Timelapse is not installed in $InstallDir."
	sudo "$Exe" uninstall
	read -r -p "Also delete the program files in $InstallDir? Settings and images are kept either way. [y/N] " answer
	if [ "${answer,,}" == "y" ]; then
		sudo rm -rf "$InstallDir"
		echo "Removed $InstallDir."
	fi
}

if [ "${1:-}" = "-i" ]; then
	InstallApp
elif [ "${1:-}" = "-u" ]; then
	UninstallApp
else
	echo "Timelapse installer. Choose an option:"
	COLUMNS=12
	select choice in "Install/Update and run Timelapse" "Uninstall Timelapse" "Cancel"; do
		case $choice in
			Install*) InstallApp; break ;;
			Uninstall*) UninstallApp; break ;;
			Cancel) exit 0 ;;
		esac
	done
fi
