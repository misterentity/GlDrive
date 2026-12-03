# Signing keys

## checksum-private.pem (gitignored)
RSA-2048 private key used by `release.ps1` to sign `checksums.sha256` for every release.

**Never commit this file.** It is in `.gitignore` at repo root.

If lost: generate a new keypair, replace `ChecksumPublicKeyPem` in `src/GlDrive/Services/UpdateChecksumSignature.cs`,
and ship a new release. Old clients (with the previous embedded public key) will refuse the new release —
users must reinstall manually.

To regenerate:
```bash
mkdir -p installer/keys
dotnet run --project /tmp/genkey
# (or any equivalent that calls RSA.Create(2048).ExportRSAPrivateKeyPem())
```

## Rotating the signing key
`UpdateChecksumSignature.TrustedPublicKeysPem` is a list; a release is accepted when its
signature verifies against any key in it. That allows a planned rotation with no manual reinstall:

1. Generate the new keypair. Keep the new private key out of the repo, next to the current one.
2. Add the new **public** key to `TrustedPublicKeysPem` as a second entry. Do not remove the old one.
3. Ship at least one release signed with the **old** private key. Every install that takes it
   now trusts both keys.
4. Once that release has reached the installs you care about, switch `release.ps1` to sign with
   the new private key (replace `checksum-private.pem`).
5. In a later release, remove the old public key from the list and update `checksum-public.pem`.

An install that skipped the step-3 release cannot verify a release signed with the new key and
has to be reinstalled manually, so leave a generous gap between steps 3 and 4. If the old private
key is compromised rather than retired, skip the wait: remove its public key immediately and
accept the manual reinstall, because anyone holding it can sign a release old clients will trust.

## checksum-public.pem (committed)
For reference only. The active public key lives embedded as a constant in `UpdateChecksumSignature.cs`.
Keep this file in sync with the embedded constant.

## codesign.pfx (gitignored, optional)
For Authenticode signing of the installer + inner GlDrive.exe. Acquire from a trusted CA
(DigiCert / Sectigo / etc.) for production use, or generate a self-signed cert with
`New-SelfSignedCertificate` for local testing.

`release.ps1` does not yet invoke signtool — add that step when you have a cert.
