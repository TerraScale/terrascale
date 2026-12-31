install_terrascale() (
    set -eu
    umask 077
    base=https://github.com/TerraScale/terrascale/releases/download
    case "$(uname -m)" in
        x86_64|amd64) arch=x64 ;;
        arm64|aarch64) arch=arm64 ;;
        *) echo "Use a 64-bit Intel or Arm computer." >&2; exit 1 ;;
    esac
    case "$(uname -s)" in
        Darwin) os=osx ;;
        Linux)
            os=linux
            if ldd --version 2>&1 | grep -qi musl || [ -f /etc/alpine-release ]; then
                os=linux-musl
                if [ "$arch" != x64 ]; then
                    echo "Use a glibc Linux distribution on Arm." >&2
                    exit 1
                fi
            fi ;;
        *) echo "On Windows, use https://terrascale.tech/install.ps1" >&2; exit 1 ;;
    esac
    name=ts-$os-$arch
    bin=$HOME/.terrascale/bin
    mkdir -p "$bin"
    tmp=$(mktemp -d "$bin/.install.XXXXXXXX")
    trap 'rm -rf -- "$tmp"' EXIT
    trap 'exit 1' HUP INT TERM
    curl -fsSL "$base/cli-latest/$name.manifest" -o "$tmp/manifest"
    read -r version file expected size < "$tmp/manifest"
    [ "$file" = "$name" ] || exit 1
    printf '%s\n' "$version" | LC_ALL=C grep -Eq '^(0|[1-9][0-9]*)[.](0|[1-9][0-9]*)[.](0|[1-9][0-9]*)$' || exit 1
    curl -fsSL "$base/cli-v$version/$name" -o "$tmp/ts"
    if command -v sha256sum >/dev/null; then
        actual=$(sha256sum < "$tmp/ts")
    else
        actual=$(shasum -a 256 < "$tmp/ts")
    fi
    if [ "${actual%% *}" != "$expected" ] || [ "$(wc -c < "$tmp/ts")" -ne "$size" ]; then
        echo "Checksum failed. Run the installer again." >&2
        exit 1
    fi
    chmod 700 "$tmp/ts"
    mv -f "$tmp/ts" "$bin/ts"
    line=$(cat <<'PATH_LINE'
case ":$PATH:" in *":$HOME/.terrascale/bin:"*) ;; *) export PATH="$HOME/.terrascale/bin:$PATH" ;; esac
PATH_LINE
    )
    login=$HOME/.profile
    for rc in "$HOME/.bash_profile" "$HOME/.bash_login" "$HOME/.profile"; do
        if [ -f "$rc" ]; then login=$rc; break; fi
    done
    mkdir -p "${ZDOTDIR:-$HOME}"
    for rc in "$HOME/.bashrc" "$login" "${ZDOTDIR:-$HOME}/.zshrc"; do
        if ! grep -Fqx "$line" "$rc" 2>/dev/null; then
            printf '\n%s\n' "$line" >> "$rc"
        fi
    done
    fish=${XDG_CONFIG_HOME:-$HOME/.config}/fish/conf.d
    mkdir -p "$fish"
    cat > "$fish/terrascale.fish" <<'FISH_PATH'
fish_add_path "$HOME/.terrascale/bin"
FISH_PATH
    case ":$PATH:" in
        *":$bin:"*) printf 'ts deploy\n' ;;
        *) printf 'Run now\n~/.terrascale/bin/ts deploy\n\nIn new terminals\nts deploy\n' ;;
    esac
)
install_terrascale
