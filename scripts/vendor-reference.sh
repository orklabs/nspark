#!/usr/bin/env bash
# Vendors the Spark protos from the reference SDK's npm package.
#
#   scripts/vendor-reference.sh <version>        e.g. scripts/vendor-reference.sh 0.17.0
#
# The reference SDK stopped publishing .proto files after 0.10.0: github.com/buildonspark/spark
# stopped receiving code at 0b3a32a (2026-08-25). Every npm release of @buildonspark/spark-sdk
# still ships its complete schema, compiled, as a base64 FileDescriptorSet in
# src/spark-wallet/proto-descriptors.ts. This script downloads the package, checks it against the
# registry's integrity hash, and prints NSpark's protos back out of that set with
# scripts/proto-printer. Comments are not in the compiled set; the reference's src/proto/*.ts
# files carry them.
#
# NSpark's own changes, re-applied on every run:
#   - every file gets a csharp_namespace, so the generated types live under NSpark.Proto.*;
#   - spark.UpdateWalletSettingRequest's oneof master_identity_public_key is renamed to
#     master_identity_public_key_update. Under its upstream name protoc's C# generator emits a
#     ClearMasterIdentityPublicKey() method that collides with the
#     clear_master_identity_public_key field. Oneof names are not on the wire.
#
# validate/validate.proto (protoc-gen-validate) is proto2 and stays as vendored.
#
# Needs curl, tar, openssl and the .NET SDK. Rebuild and run the unit tests afterwards.
set -euo pipefail

version="${1:?usage: scripts/vendor-reference.sh <npm-version>, e.g. 0.17.0}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
proto_dir="$root/src/NSpark/Proto"
package="@buildonspark/spark-sdk"
registry="https://registry.npmjs.org/$package"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

echo "Fetching $package@$version"
curl -fsSL "$registry/$version" -o "$work/meta.json"
integrity="$(grep -o '"integrity":"sha512-[^"]*"' "$work/meta.json" | head -n 1 | sed 's/^"integrity":"sha512-//; s/"$//')"
if [[ -z "$integrity" ]]; then
  echo "error: the registry gave no sha512 integrity for $package@$version" >&2
  exit 1
fi
curl -fsSL "$registry/-/spark-sdk-$version.tgz" -o "$work/package.tgz"
actual="$(openssl dgst -sha512 -binary "$work/package.tgz" | openssl base64 -A)"
if [[ "$actual" != "$integrity" ]]; then
  echo "error: $package@$version does not match the registry's integrity hash" >&2
  exit 1
fi

descriptors="package/src/spark-wallet/proto-descriptors.ts"
tar -xzf "$work/package.tgz" -C "$work" "$descriptors"

dotnet run --project "$root/scripts/proto-printer" --configuration Release -- \
  --typescript "$work/$descriptors" \
  --source "$package $version (src/spark-wallet/proto-descriptors.ts)" \
  --out "$proto_dir" \
  --file common.proto=NSpark.Proto.Common \
  --file spark.proto=NSpark.Proto \
  --file spark_authn.proto=NSpark.Proto.Authn \
  --file spark_token.proto=NSpark.Proto.Token \
  --file multisig.proto=NSpark.Proto.Multisig \
  --rename-oneof spark.UpdateWalletSettingRequest.master_identity_public_key=master_identity_public_key_update

echo "Vendored $package $version into ${proto_dir#"$root"/}. Rebuild and run the unit tests."
