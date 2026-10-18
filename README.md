# Hisuite-For-Linux

**Huawei HiSuite for Linux — without Wine or a Windows VM.** Manage Huawei phones, back up data, and download official EMUI / HarmonyOS firmware from a native Linux desktop app. Includes HiSuite Proxy-style custom firmware selection.

[Download v1.0.0](https://github.com/Redminote11tech/Hisuite-For-Linux/releases/tag/v1.0.0) · [Report a bug](https://github.com/Redminote11tech/Hisuite-For-Linux/issues)

![Hisuite-For-Linux desktop interface](.github/images/home.png)

- Contacts, messages, pictures, videos, apps and internal-storage file management.
- Encrypted backup/restore, screenshots and a read-only phone preview.
- Official updates and eligible rollbacks, custom firmware selection with Huawei authorization, and PC-only firmware downloads, including `UPDATE.APP`.

![Contact management in Hisuite-For-Linux, using sample data](.github/images/contacts.png)

### Install

Download the **CachyOS / Arch Linux x86_64** package from [Releases](https://github.com/Redminote11tech/Hisuite-For-Linux/releases), then:

```sh
sudo pacman -U ./hisuite-port-1.0.0-1-x86_64.pkg.tar.zst
hisuite-for-linux
```

Connect by USB, enable USB debugging, open HiSuite on the phone, and enter its connection code. Uses ADB forwarding; no standalone HDB transport yet.

### Build

Requires the .NET 9 SDK and `adb` (`android-tools` on Arch).

```sh
dotnet build -c Release
dotnet test -c Release
dotnet run --project HiSuitePort.App -c Release
```

### Current limits

Tested primarily on the **Huawei Nova 9**; compatibility varies. Intermittent USB resets remain unresolved. Messages are read-only; remote touch control, system recovery, Windows backup import and full Windows HiSuite parity are not implemented. Back up important data before firmware operations; rollback can erase the phone. Custom firmware still needs Huawei and native device approval. Screenshots use sample data.

Made by [RedmiNote11Tech](https://github.com/Redminote11tech). Unofficial; not affiliated with Huawei. Original project code is [MIT licensed](LICENSE); Huawei assets and other exclusions are covered by [THIRD_PARTY_NOTICES](THIRD_PARTY_NOTICES). Credits: ProfessorJTJ/HISuite-Proxy, irsl, RealityNet and huite.
