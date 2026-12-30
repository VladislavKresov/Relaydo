# Releasing Relaydo

The [main release](https://github.com/VladislavKresov/Relaydo/releases/latest) contains the Windows x64 ZIP, the Ubuntu x86_64 tarball, the signed Android APK, their SHA-256 files and the plugin feed. Write the release title, the changelog and all primary release information in English.

## Prepare a stable release

1. Set the version in `Directory.Build.props`. Increase `ApplicationVersion` in the Android project for each new APK. Update [CHANGELOG.md](../CHANGELOG.md) and check the download links in the README.
2. Run the core, video and localization checks. Push a branch matching `ci/linux-*` to exercise the packaged desktop app on Ubuntu. The [Linux workflow](../.github/workflows/linux.yml) runs a private D-Bus portal with synthetic PipeWire video, Xvfb with and without MIT-SHM, XDG shortcut tests, upgrade checks and a tray host with a window manager.
3. Build the APK from the release commit for ARM64 and x86_64. Use the existing release key outside the repository. Verify the app ID, version, ABIs and signing certificate against the previous release. Test installing over the old version.
4. After CI passes on `main`, push annotated tags `v<version>` and `android-<version>` for the same commit. The [Release workflow](../.github/workflows/release.yml) prepares a draft with the tested Ubuntu package and the portable Windows package. Both desktop builds include .NET.
5. Add the signed APK and checksum to the main draft. Include the verified `plugins.json` catalog. Prepare a second draft with the identical APK and checksum on the Android tag. Existing Android clients look up that tag. Verify all file names, digests and the target commit before publication.
6. Publish the Android release without making it latest. Publish the main stable release as latest. Windows checks the latest release, Ubuntu checks `linux-*` and `v*`, and Android checks `android-*`. Do not replace assets of an existing published version.
7. Download the public files and verify their hashes. Check that the previous versions detect the update, keep their profiles and stop offering it after installation. Keep signing keys, credentials and local build outputs out of version control.

## Platform prereleases

Use tags such as `v0.4.0-alpha.1` for desktop previews. The release workflow creates a draft. The separate `linux-<version>-alpha.<number>` workflow publishes an Ubuntu-only prerelease automatically after verification. Do not use the Ubuntu-only tag for a coordinated stable release.

Preview users must enable **Include prereleases** to see a preview. Stable releases are visible with that setting on or off.
