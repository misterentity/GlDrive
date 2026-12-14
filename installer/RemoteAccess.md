# GlDrive Remote setup

The x64 Windows installer includes an optional Tailscale component for connecting from outside the home network. Select it on the additional tasks page. Setup skips existing Tailscale installations and leaves Tailscale installed when GlDrive is removed. Installing Tailscale alone does not enable GlDrive Remote or sign in to a network.

1. Sign in to Tailscale on Windows and on the iPhone using the same account. Keep both connected. No exit node is needed.
2. On the PC, open **GlDrive → Settings → Remote**. Enable private connections and confirm that the Tailscale address appears. If you also want a direct Wi-Fi connection, enable the LAN option and choose the home adapter. Apply remote settings and approve the scoped firewall rules.
3. Choose **Pair a device** and scan the one-time code from GlDrive Remote on the physical iPhone. Stop iPhone Mirroring before using the camera.
4. If already paired over Wi-Fi, reconnect once while still at home. Tap the iPhone icon to verify the Tailscale address is saved. No new pairing is required.
5. Test with Wi-Fi off and Tailscale connected. Leave the PC awake and GlDrive running. Do not forward the GlDrive port on the router.

## Building

Run `installer/build.ps1` with the normal .NET and Inno Setup prerequisites. The build verifies the cached x64 MSI in `installer/deps` against its SHA-256 and Authenticode publisher. If missing, it fetches the pinned version from the official Tailscale package host. To update the dependency, review the version and digest in `TailscalePackage.ps1` together and run `installer/tests/Test-TailscalePackage.ps1`.

The setup executable embeds the MSI. The portable app ZIP and in-app updates do not install Tailscale. Setup runs the MSI only when the optional task is selected. Silent deployments can select it explicitly with `/MERGETASKS="tailscale"`.
