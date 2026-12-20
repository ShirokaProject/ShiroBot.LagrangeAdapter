# Mac 7.0.5-55173 Zig backend

Use the actual Mac 7.0.5-55173 backend either with `AppInfoPreset` set to
`Mac 7.0.5-55173` (embedded V2 `SdkInfo` preset matching the loaded QQ
7.0.5-55173 AppInfo), or with `AppInfoPreset` set to `自定义`, `Protocol` set
to `MacOs`, and `FetchAppInfo` set to `true` (leaving inline `AppInfo` and
`AppInfoPath` empty) to pull the backend's per-account `Guid`, `DeviceName`,
and device profile fields. Set `Uin` to the account already bound to that
deployment, and `SignToken` to its authorized HTTP token.

`SignServer` accepts either the service origin or its versioned prefix, for
example `http://127.0.0.1:13132` or
`http://127.0.0.1:13132/mac/7.0.5-55173`. AppInfo comes from the same prefix.
The built-in Mac 7.0.3 preset is a different version and must not be selected
for this backend.

The adapter imports the persistent GUID and device name returned with AppInfo.
Leave `DeviceName` empty to use that name. A valid saved session with another
GUID is rejected before connection; the original session stays on disk. Use
the session belonging to the backend's device. The signing provider also
rejects mismatched accounts and GUIDs before sending HTTP requests.

The executable ContractChecks program has a focused local check:

```sh
dotnet run --project tests/ContractChecks/ContractChecks.csproj \
  -p:ShiroBotPrepareDevelopmentHost=false -- --mac-backend
```

The private integration verifier exercised both HTTP formats, long/short
signatures, session serialization, backend restart and two authenticated SSO
refreshes. This verifies the adapter-to-backend path. It does not establish
a fresh Tencent login or acceptance of an arbitrary business packet.
