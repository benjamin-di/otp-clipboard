# Building a Windows package

The [source installer](../README.md#install-from-source) registers a development build. The packaging script instead creates an **unsigned** self-contained MSIX for validation or Store submission. Do not distribute an unsigned MSIX as an installer. The [GitHub download](#github-releases) uses the unpacked development files.

Use a clean checkout of the reviewed commit, a current .NET 10 SDK, PowerShell 7 and the Windows SDK with MakeAppx. Run from the repository root.

```powershell
dotnet build OtpClipboard.sln -c Release -p:TreatWarningsAsErrors=true
dotnet test OtpClipboard.sln -c Release --no-build
./tests/packaging/Invoke-PackagingTests.ps1 -IncludeBuildCheck
./scripts/package-msix.ps1 -Mode Development -Architecture x64
```

Each run uses a fresh directory under `artifacts/msix`. Pass `-StageOnly` to check the layout without packing. A staging pass does not establish installability. The publish includes the tray app and its runtime. Rebuild for applicable .NET servicing fixes.

## Store candidate

Supply the reserved identity and display names exactly as Partner Center shows them. The development publisher and package name are rejected. Set a new four-part version with a nonzero major and zero revision. Supply the highest earlier submission as `-PreviousVersion` for upgrades. For the first submission, replace `-PreviousVersion $previousVersion` with `-InitialRelease`.

```powershell
./scripts/package-msix.ps1 -Mode Store -Architecture x64 `
  -Version $newVersion -PreviousVersion $previousVersion `
  -PackageName $identityName -Publisher $publisher `
  -DisplayName $productName -PublisherDisplayName $publisherName
```

The Store target starts at Windows 11 build 26100. Test on a supported x64 edition at the minimum build. ARM64 is a build candidate until native tests pass. If shipping both architectures, use matching versions and verify the resulting bundle.

Keep the metadata and validation results with the release record. Check the commit, resolved SDK and runtime, architecture, version, identity and SHA-256 before upload. Never put a signing key, credentials or a test audience in a package. Keep any disposable test-signed copy for the Windows App Certification Kit on an isolated test machine. Submit only the verified unsigned upload to the Store.

## Private testing and recovery

1. Review the [privacy policy](../PRIVACY.md), permissions and support links. Confirm the reserved identity, content rating, full-trust justification and synthetic screenshots. Use a private audience and no automatic public date.
2. Install through the authenticated Store link on clean Windows with a standard account, no SDK, no separate runtime, no Developer Mode and no manual certificate trust. Check the delivered package identity, Windows signature and version separately from the upload digest.
3. Run setup with synthetic data. Test the sample before granting access, permission denial, retry and revocation. Check each source alone, all sources off, manual scan, lock, pause, clipboard replacement and expiry. Use a test mailbox for Outlook. Check Hello cancellation and unavailability. Check relaunch, sign-in and coexistence with a stopped development copy.
4. Install a higher private version while the tray is running. Verify one listener, retained choices, Outlook opt-out and permission state. Test removal. Record the OS, architecture and results. Resolve certification feedback and repeat failed checks before considering public visibility.
5. For a regression, stop distribution where possible. Rebuild the last compatible behavior under a higher version while retaining the current consent schema and privacy controls. Test recovery through the same channel. Downgrades and uninstalling can lose settings.

Public availability requires a separate decision. Update the primary install link only after the public listing and installation work.

## GitHub Releases

The x64 download uses the validated development layout, including its runtime and license. Run `./scripts/package-zip.ps1 -OutputDir ./artifacts/download` from the repository root with a fresh output directory. The script runs MakeAppx, packs the loose files separately and verifies every ZIP entry. Use `-StageOnly` for local ZIP checks without MakeAppx. Only the ZIP and its SHA-256 go on the release.

Keep `VERSION` and the version in `Directory.Build.props` aligned. Put the release notes under a new `## [X.Y.Z] - YYYY-MM-DD` heading at the top of the changelog. After Windows CI passes, tag the current main commit `vX.Y.Z`. The release workflow repeats CI, exercises the installer on a disposable Windows runner and publishes the tested archive. A failed run should be investigated before retrying. Never replace an existing release asset. Fix regressions in a higher version.

The ZIP requires Developer Mode and manual updates. Rebuild for applicable runtime servicing updates. Keep Store credentials and identities out of this workflow.
