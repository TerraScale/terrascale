namespace TerraScale.Cli.Toolchains;

internal sealed record Archive(string Url, string Sha256, long Bytes, string? Component = null);

internal static class Releases
{
    internal static Archive[] For(string language, string platform) => (language, platform) switch
    {
        ("go", "linux-x64") => [
            new("https://dl.google.com/go/go1.27.5.linux-amd64.tar.gz", "174b28eaedab04ef98bf14ee72d24122d14f66fcde618c76028b61d9f88fff91", 70771336),
        ],
        ("ts", "linux-x64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-linux-x64.zip", "8611ba935af886f05a6f38740a15160326c15e5d5d07adef966130b4493607ed", 38253527),
        ],
        ("csharp", "linux-x64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-linux-x64.tar.gz", "1cd08a89c9ec94222d3f2fdcc20afa744e1350c3d1f05f491eb294b3a6ccaef4", 211478232),
        ],
        ("zig", "linux-x64") => [
            new("https://ziglang.org/download/0.15.2/zig-x86_64-linux-0.15.2.tar.xz", "02aa270f183da276e5b5920b1dac44a63f1a49e55050ebde3aecc9eb82f93239", 53733924),
        ],
        ("clang", "linux-x64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-x86_64-linux.tar.gz", "87d1d1a2879d139cdc624b968efad3d4a97b8078cdff95e63ac88ecafd1a0171", 119441678),
        ],
        ("dart", "linux-x64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-linux-x64-release.zip", "a3adc63537fd9b84a3cc53bd3efff002f9360afb73ca9da6c43e1295e1b1051c", 267312916),
        ],
        ("rust", "linux-x64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-x86_64-unknown-linux-gnu.tar.xz", "e4b015cbd2cc8abd44ab79e97f813e9f6053069ef1cb3093829d2f25e1a6baed", 84501412, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-x86_64-unknown-linux-gnu.tar.xz", "3e345d27736d3fd84da125f6d9023c493bceaa3a8a6d5007cb3988a28fbca20e", 10823024, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-x86_64-unknown-linux-gnu.tar.xz", "6114df92459b012144a6cdefd7779549344a115cb145d55541a51cba7719b3b4", 31844388, "rust-std-x86_64-unknown-linux-gnu"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.xz", "1c3f2ed2d67298a7eb30cda94c782005558855d56c8ef64990301a656f4bce62", 24772452, "rust-std-wasm32-wasip1"),
        ],
        ("go", "linux-arm64") => [
            new("https://dl.google.com/go/go1.27.5.linux-arm64.tar.gz", "6646f0fca41f88090aef3ebbfc2b93a80b33c329f16f8a140302809eea0ebbdb", 67208130),
        ],
        ("ts", "linux-arm64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-linux-aarch64.zip", "d13944da12a53ecc74bf6a720bd1d04c4555c038dfe422365356a7be47691fdf", 37957120),
        ],
        ("csharp", "linux-arm64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-linux-arm64.tar.gz", "494a1a10199b0830bdad25655e14cffcb173b324571e3651498a50a2d91eb690", 203538561),
        ],
        ("zig", "linux-arm64") => [
            new("https://ziglang.org/download/0.15.2/zig-aarch64-linux-0.15.2.tar.xz", "958ed7d1e00d0ea76590d27666efbf7a932281b3d7ba0c6b01b0ff26498f667f", 49471996),
        ],
        ("clang", "linux-arm64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-arm64-linux.tar.gz", "052ad773397dc9e5aa99fb4cfef694175e6b1e81bb2ad1d3c8e7b3fc81441b7c", 119258587),
        ],
        ("dart", "linux-arm64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-linux-arm64-release.zip", "7558b59d3e4c1155a18227a57cbeef7d03169037cb56c08a7e09dca0b80bf8f5", 263891445),
        ],
        ("rust", "linux-arm64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-aarch64-unknown-linux-gnu.tar.xz", "accc191a7172350b5e14938f3469e56eabd61be07633546dbd7d8191d226a16a", 69702612, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-aarch64-unknown-linux-gnu.tar.xz", "4fcfeadf7d1bf075a53fc34f2aa9bbecb8e31eb67b94703238b7c74ce6583dd8", 10466300, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-aarch64-unknown-linux-gnu.tar.xz", "dab6c2ead08407a4c2ab2b28939811caa30d52d5119ef514f38cbef621748926", 32110944, "rust-std-aarch64-unknown-linux-gnu"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.xz", "1c3f2ed2d67298a7eb30cda94c782005558855d56c8ef64990301a656f4bce62", 24772452, "rust-std-wasm32-wasip1"),
        ],
        ("go", "osx-x64") => [
            new("https://dl.google.com/go/go1.27.5.darwin-amd64.tar.gz", "830cfc7aa9cac957f03908131bee2a0e0e5d5b22f1596e2b5dcdd8740e1ee597", 71849432),
        ],
        ("ts", "osx-x64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-darwin-x64.zip", "c4fe2b9247218b0295f24e895aaec8fee62e74452679a9026b67eacbd611a286", 24671586),
        ],
        ("csharp", "osx-x64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-osx-x64.tar.gz", "e46906134bc066ddc2a4633ef337e46a73d8c4254d6e48a7d04f564efe9ef8b9", 210524664),
        ],
        ("zig", "osx-x64") => [
            new("https://ziglang.org/download/0.15.2/zig-x86_64-macos-0.15.2.tar.xz", "375b6909fc1495d16fc2c7db9538f707456bfc3373b14ee83fdd3e22b3d43f7f", 55800460),
        ],
        ("clang", "osx-x64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-x86_64-macos.tar.gz", "d0de2fd3ea5c57060efa87e4356c164bec3689972f2386f0c9a89c58e10cec8d", 113028367),
        ],
        ("dart", "osx-x64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-macos-x64-release.zip", "3a5bac17aa214cbfa33a0a8ece6152c81a17c39ecb92e1c783c852f6f66fde3c", 240557357),
        ],
        ("rust", "osx-x64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-x86_64-apple-darwin.tar.xz", "d61902508b0d27d80202540b96326879125dbb2c64c87094f095b471d6084f13", 61116088, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-x86_64-apple-darwin.tar.xz", "af6b1252140c0588bb43a0e443844dc7969996afc3212ffcccee4a2fc3d28fa9", 9425172, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-x86_64-apple-darwin.tar.xz", "7ba6198488cbb87776cabcb0b711f885a2f3e7fa8ec33b121c48f52c880a01f3", 30928796, "rust-std-x86_64-apple-darwin"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.xz", "1c3f2ed2d67298a7eb30cda94c782005558855d56c8ef64990301a656f4bce62", 24772452, "rust-std-wasm32-wasip1"),
        ],
        ("go", "osx-arm64") => [
            new("https://dl.google.com/go/go1.27.5.darwin-arm64.tar.gz", "fc3e42ad253316ca380b8c79650e5949a2070035240bcba14020400eef19d2b0", 68324942),
        ],
        ("ts", "osx-arm64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-darwin-aarch64.zip", "6f5a3467ed9caec4795bf78cd476507d9f870c7d57b86c945fcb338126772ffc", 22342227),
        ],
        ("csharp", "osx-arm64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-osx-arm64.tar.gz", "16e112174b7fb592eee2d0acd1c1cc9191ff4f365fc1b16fb6c2f55ea82de041", 201069458),
        ],
        ("zig", "osx-arm64") => [
            new("https://ziglang.org/download/0.15.2/zig-aarch64-macos-0.15.2.tar.xz", "3cc2bab367e185cdfb27501c4b30b1b0653c28d9f73df8dc91488e66ece5fa6b", 50635984),
        ],
        ("clang", "osx-arm64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-arm64-macos.tar.gz", "e11552913e3f99e834d7fe7da1bd081abaf764759ed76b6097a34c63fc83665e", 111352175),
        ],
        ("dart", "osx-arm64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-macos-arm64-release.zip", "d2d889b38065b497a713ec766c88c73e2f057a3f47b0217b003e3aadcecbb57f", 237559991),
        ],
        ("rust", "osx-arm64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-aarch64-apple-darwin.tar.xz", "363255fc6383e76914f449499d3262fffa7cedbd1f3141f43a042656372ed1f4", 51290368, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-aarch64-apple-darwin.tar.xz", "b0605e3bfa84d23e6566f91c8b7451b75f45ea20bb43ebb86c646c48ddfc6d37", 8791704, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-aarch64-apple-darwin.tar.xz", "7122678529507c84881fe191fa2be6d28014b9cbf73723853d161680bffe2b0d", 31103460, "rust-std-aarch64-apple-darwin"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.xz", "1c3f2ed2d67298a7eb30cda94c782005558855d56c8ef64990301a656f4bce62", 24772452, "rust-std-wasm32-wasip1"),
        ],
        ("go", "win-x64") => [
            new("https://dl.google.com/go/go1.27.5.windows-amd64.zip", "d32fac0b088b92c35df5c230fd5e8a71f3b68c5196c5c53dd349cbcb989e1847", 79174232),
        ],
        ("ts", "win-x64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-windows-x64.zip", "066f8694f8b7d8df592452746d18f01710d4053e93030922dbc6e8c34a8c4b9f", 41281263),
        ],
        ("csharp", "win-x64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-win-x64.zip", "de706aea182b1552e652f6e8827ccf0b8d6ee3e6ab52f924df6b2aebc34286e2", 337986752),
        ],
        ("zig", "win-x64") => [
            new("https://ziglang.org/download/0.15.2/zig-x86_64-windows-0.15.2.zip", "3a0ed1e8799a2f8ce2a6e6290a9ff22e6906f8227865911fb7ddedc3cc14cb0c", 92614574),
        ],
        ("clang", "win-x64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-x86_64-windows.tar.gz", "6c19b820577486f00332ad8d04ac506da67b0892316b8d485371a58cbf216dee", 535368492),
        ],
        ("dart", "win-x64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-windows-x64-release.zip", "179396a62dfd606ee357569587fd7a19fdb37a97470394fde0c2130059ad1449", 231467670),
        ],
        ("rust", "win-x64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-x86_64-pc-windows-msvc.tar.gz", "9531527060ef4ac0af7a7e72555f82b697be75ccb0930876adf3bdbfcd5745aa", 138142437, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-x86_64-pc-windows-msvc.tar.gz", "9d88f2520fb65d927d376d5511dade17e24135eabc4aa2beab2b663c7c33288e", 13630563, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-x86_64-pc-windows-msvc.tar.gz", "97234df794d95805810132e678eedc5e4f27648ba0730f27a5da8c301171f2f0", 37789848, "rust-std-x86_64-pc-windows-msvc"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.gz", "2954380a3d957637b436ce9e8fb63d5dbaa8f7127d25eccef2d0dfaca04c7785", 37405092, "rust-std-wasm32-wasip1"),
        ],
        ("go", "win-arm64") => [
            new("https://dl.google.com/go/go1.27.5.windows-arm64.zip", "b7e41817ec8dac63a69df507c489b0ea4d958e7fd14fd16e2cf3656b14abf2ef", 75269911),
        ],
        ("ts", "win-arm64") => [
            new("https://github.com/oven-sh/bun/releases/download/bun-v1.3.11/bun-windows-aarch64.zip", "c7f661d7529ec3f2fdfc1eac39a760c65f526955bce06b74859c532cb4bf00d7", 39390849),
        ],
        ("csharp", "win-arm64") => [
            new("https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-win-arm64.zip", "526d4888adc79ab826de0de9eb351891ac0d0f6b6cd452ef9adcb358481dad29", 326079495),
        ],
        ("zig", "win-arm64") => [
            new("https://ziglang.org/download/0.15.2/zig-aarch64-windows-0.15.2.zip", "b926465f8872bf983422257cd9ec248bb2b270996fbe8d57872cca13b56fc370", 88464585),
        ],
        ("clang", "win-arm64") => [
            new("https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-29/wasi-sdk-29.0-arm64-windows.tar.gz", "694198d0ec9e949ec2e85e6e99fc13339ea82f699ad9fe5590d97955899f8904", 536844498),
        ],
        ("dart", "win-arm64") => [
            new("https://storage.googleapis.com/dart-archive/channels/stable/release/3.14.5/sdk/dartsdk-windows-arm64-release.zip", "f687fe7bba5c25c4e41fc3ed27579143e21a58ce11b6e6b2acc2e5963851cc79", 167025994),
        ],
        ("rust", "win-arm64") => [
            new("https://static.rust-lang.org/dist/2026-12-24/rustc-1.101.0-aarch64-pc-windows-msvc.tar.gz", "77dc76d45a9a6658c2ac57ed6f9a6f9086abcd295b79b7af23505040ca400491", 135772104, "rustc"),
            new("https://static.rust-lang.org/dist/2026-12-24/cargo-1.101.0-aarch64-pc-windows-msvc.tar.gz", "734f3cfe8e5025e1d23726d9e5d16108f017c5c96ea949d0cf74e87392f6e2d8", 16145912, "cargo"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-aarch64-pc-windows-msvc.tar.gz", "366a875c27c793fed3d165ebe4758dcec3d2ccf4d096638e04bf066816845f77", 37810828, "rust-std-aarch64-pc-windows-msvc"),
            new("https://static.rust-lang.org/dist/2026-12-24/rust-std-1.101.0-wasm32-wasip1.tar.gz", "2954380a3d957637b436ce9e8fb63d5dbaa8f7127d25eccef2d0dfaca04c7785", 37405092, "rust-std-wasm32-wasip1"),
        ],
        ("kotlin", _) => [new("https://github.com/JetBrains/kotlin/releases/download/v2.3.20/kotlin-compiler-2.3.20.zip", "222ba516cdc4052ce0be9d2ec6adf3c5c64fc53156d7dd91d1f5317809431b98", 83071760)],
        ("swift", "linux-x64") => [
            new("https://download.swift.org/swift-6.2.3-release/ubuntu2404/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE-ubuntu24.04.tar.gz", "3e0b8eaf9210131a1756e6a1a9e9103bac83609a0ae604d6f2e791053f98f115", 1008246081),
            new("https://download.swift.org/swift-6.2.3-release/wasm-sdk/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE_wasm.artifactbundle.tar.gz", "394040ecd5260e68bb02f6c20aeede733b9b90702c2204e178f3e42413edad2a", 106076768),
        ],
        ("blood", "linux-x64") => [new("https://github.com/anomalyco/blood/releases/download/v0.0.28/blood-0.0.28-linux-x86_64.tar.gz", "6722f48ec0407017595c0539682077132385607710f1657e3766884a6483365b", 149681457)],
        ("wabt", "linux-x64") => [new("https://github.com/WebAssembly/wabt/releases/download/1.0.42/wabt-1.0.42-linux-x64.tar.gz", "84895407a6bbb80e918f33b16b2fb2206021c150b6bc9ff6f761263a745ab131", 4761911)],
        ("python", "linux-x64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-x86_64-unknown-linux-gnu-install_only_stripped.tar.gz", "5f30d27b1b62ad31d6a229d8da25a8d331fecde5ee64f8aef0ed53be0dadd0a3", 28534998)],
        ("javac", "linux-x64") => [new("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_x64_linux_hotspot_21.0.13.1_2.tar.gz", "bb8a93f9ae6e7a693b2b721e85dbeff26ae1a77447985a8d7afcdd9c7cf6222e", 207869899)],
        ("blood", "linux-arm64") => [new("https://github.com/anomalyco/blood/releases/download/v0.0.28/blood-0.0.28-linux-arm64.tar.gz", "657610f36a2c0b04148a651f2f1308f58ef304e11f2991a4b7e0ad2207db1bce", 147749385)],
        ("wabt", "linux-arm64") => [new("https://github.com/WebAssembly/wabt/releases/download/1.0.42/wabt-1.0.42-linux-arm64.tar.gz", "a7632c1cc66f70886441842ecf5a2ffa91a98c79e026059458451234ad013ea8", 4817547)],
        ("python", "linux-arm64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-aarch64-unknown-linux-gnu-install_only_stripped.tar.gz", "d7724ebe89a9e37ebd1e973f618c691dc434dd588994b41847215689a2e3bba0", 28926096)],
        ("javac", "linux-arm64") => [new("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_aarch64_linux_hotspot_21.0.13.1_2.tar.gz", "8c72816a6b308842d5ed1f13e5826b69c567da4784f7238d7e800efa71fe54b1", 206031041)],
        ("python", "osx-x64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-x86_64-apple-darwin-install_only_stripped.tar.gz", "56b1ed9e7e9a6b70e827026058a0fdba5bbaab843df22d0da376a05a99feea15", 24261819)],
        ("javac", "osx-x64") => [new("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_x64_mac_hotspot_21.0.13.1_2.tar.gz", "1b5eff1741bb83d32e2e19aade71452bb42e40f047c01d3e178d438304c9a26d", 193986883)],
        ("blood", "osx-arm64") => [new("https://github.com/anomalyco/blood/releases/download/v0.0.28/blood-0.0.28-macos-arm64.tar.gz", "67037f4b13d6e8eacfd9f320dac2a02f9f6fe393263bed06d02ba281db2d9ee1", 144471951)],
        ("wabt", "osx-arm64") => [new("https://github.com/WebAssembly/wabt/releases/download/1.0.42/wabt-1.0.42-macos-arm64.tar.gz", "3f654779b436c628db3ca4323c51538815f5fbc887a6d5f3bb1c18d36281e240", 3695890)],
        ("python", "osx-arm64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-aarch64-apple-darwin-install_only_stripped.tar.gz", "4532afc17efb9c01267f8ff8e691b5cbd7479e5dfa77c8987043c8d6124af2c8", 24527281)],
        ("javac", "osx-arm64") => [new("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_aarch64_mac_hotspot_21.0.13.1_2.tar.gz", "48067f2b7c958ed104a9d8a5749be7d25220b0a356b4d2d1bcfaab3e16ad0b14", 199772678)],
        ("blood", "win-x64") => [new("https://github.com/anomalyco/blood/releases/download/v0.0.28/blood-0.0.28-windows-x86_64.zip", "096ab95093b94792736121437f43f5eed7a240d14030196c126db79dd1f6aa0b", 129425723)],
        ("wabt", "win-x64") => [new("https://github.com/WebAssembly/wabt/releases/download/1.0.42/wabt-1.0.42-windows-x64.tar.gz", "62f1eb2b51aa57cf0f0b8ba333bf2c72a049930aa9c5de01dcad271c4fe48c88", 6519558)],
        ("python", "win-x64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-x86_64-pc-windows-msvc-install_only_stripped.tar.gz", "6d08094757f2f7a0dc7bd6f64bdbd4cab2210c4ba203344cd496b1d506c0379e", 25522169)],
        ("javac", "win-x64") => [new("https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13.1%2B2/OpenJDK21U-jdk_x64_windows_hotspot_21.0.13.1_2.zip", "bbebea1469996b276683c9299c227b294f85c847039c82633218186a4ad4fbf2", 205447663)],
        ("python", "win-arm64") => [new("https://github.com/astral-sh/python-build-standalone/releases/download/20261215/cpython-3.11.18%2B20261215-aarch64-pc-windows-msvc-install_only_stripped.tar.gz", "f4ae5677af32e6f636cfd6d28ec94a1a813c31b2d0761c0c717547a5efd7ad0e", 24545836)],
        ("swift", "linux-arm64") => [
            new("https://download.swift.org/swift-6.2.3-release/ubuntu2404-aarch64/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE-ubuntu24.04-aarch64.tar.gz", "48dc99bcabc54feadd2942f4830be854ca2396e2db4ca4ec6b6c926a25c87d55", 993835022),
            new("https://download.swift.org/swift-6.2.3-release/wasm-sdk/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE_wasm.artifactbundle.tar.gz", "394040ecd5260e68bb02f6c20aeede733b9b90702c2204e178f3e42413edad2a", 106076768),
        ],
        ("swift", "osx-x64" or "osx-arm64") => [
            new("https://download.swift.org/swift-6.2.3-release/xcode/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE-osx.pkg", "c1ed84cf543286c549caaccc47e0b47d8c61c3c8fedbce1205dedcbebe7601a8", 1726770352),
            new("https://download.swift.org/swift-6.2.3-release/wasm-sdk/swift-6.2.3-RELEASE/swift-6.2.3-RELEASE_wasm.artifactbundle.tar.gz", "394040ecd5260e68bb02f6c20aeede733b9b90702c2204e178f3e42413edad2a", 106076768),
        ],
        ("swift-runtime", "linux-x64") => [
            new("https://deb.debian.org/debian/pool/main/i/icu/libicu72_72.1-3+deb12u1_amd64.deb", "f7f6f99c6d7b025914df2447fc93e11d22c44c0c8bdd8b6f36691c9e7ddcef88", 9376124),
            new("https://deb.debian.org/debian/pool/main/libx/libxml2/libxml2_2.9.14+dfsg-1.3~deb12u6_amd64.deb", "4460e39dda10a815881374217cde08474747cfa018358cd8612c14b390eff53b", 688760),
            new("https://deb.debian.org/debian/pool/main/n/ncurses/libncurses6_6.4-4_amd64.deb", "72300f09f02669c06c99b641ea795d52300ec7eb65eaccddf7bc3b72934f0ef5", 103136),
            new("https://deb.debian.org/debian/pool/main/n/ncurses/libtinfo6_6.4-4_amd64.deb", "072d908f38f51090ca28ca5afa3b46b2957dc61fe35094c0b851426859a49a51", 331352),
            new("https://deb.debian.org/debian/pool/main/s/sqlite3/libsqlite3-0_3.40.1-2+deb12u2_amd64.deb", "a8d78b40e9b4e422224aeebfe0e4dfc243f6acf3532490b0c05480d4283d41e2", 838808),
            new("https://deb.debian.org/debian/pool/main/x/xz-utils/liblzma5_5.4.1-1+deb12u1_amd64.deb", "f96d8876b53ec89d76a992bc199679b818cf518225a768954d9451fb556a4eb7", 205732),
        ],
        ("swift-runtime", "linux-arm64") => [
            new("https://deb.debian.org/debian/pool/main/i/icu/libicu72_72.1-3+deb12u1_arm64.deb", "4f5d892fd81110435e45ed0a5f1b12899d7ff989d51db283cbc043f5631646d8", 9202292),
            new("https://deb.debian.org/debian/pool/main/libx/libxml2/libxml2_2.9.14+dfsg-1.3~deb12u6_arm64.deb", "0bc00975e459387535a4bbabe98a398f0e77c9ab82474face18d01ae8ed0dae4", 620500),
            new("https://deb.debian.org/debian/pool/main/n/ncurses/libncurses6_6.4-4_arm64.deb", "bb5013fc7f24f3ed740d50449bfea3fb4ffce1e33787b6bc7f82ea3d377bc03c", 93900),
            new("https://deb.debian.org/debian/pool/main/n/ncurses/libtinfo6_6.4-4_arm64.deb", "baef0f6776f84c7eed4f1146d6e5774689567dad43216894d41da02e6608e4b3", 324548),
            new("https://deb.debian.org/debian/pool/main/s/sqlite3/libsqlite3-0_3.40.1-2+deb12u2_arm64.deb", "a690f7f2aa6435bd1fd7cbbd2216acb9acbb8c48c9721f2c195766375439eb13", 785596),
            new("https://deb.debian.org/debian/pool/main/x/xz-utils/liblzma5_5.4.1-1+deb12u1_arm64.deb", "647ce9d81e41c30071ce6ac0d3324579216a33aaa1d28971d6952315f6a95a75", 199508),
        ],
        _ => []
    };
}
