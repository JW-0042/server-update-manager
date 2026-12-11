# Server Update Manager

GUI nástroj pre administrátorov: cez WinRM ukáže, ktoré Windows servery majú v Software Center (ConfigMgr) čakajúce updaty, nainštaluje ich bez reštartu, ukáže pending reboot a servery reštartuje, paralelne alebo jeden po druhom.

## Čo vie

- **Prihlásenie** zadaným doménovým účtom. Heslo je len v pamäti, nikdy sa neukladá.
- **AD prehliadač**: vyhľadá povolené počítačové účty so serverovým OS (LDAP, bez RSAT), filter podľa názvu, OS a neaktivity.
- **Vlastné skupiny** serverov (lokálne v `%APPDATA%\ServerUpdateManager\groups.json`), import / export. Viac skupín naraz = akcia na ich zjednotení.
- **Akcie** na označených serveroch, alebo na všetkých serveroch vybraných skupín:
  - *Zistiť stav*: OS, posledný boot, updaty zo Software Center, pending reboot.
  - *Inštalovať updaty*: všetky, ktoré Software Center ponúka (`CCM_SoftwareUpdatesManager.InstallUpdates`), bez reštartu, so sledovaním priebehu.
  - *Skontrolovať reboot*: ConfigMgr (`DetermineIfRebootPending`), CBS, Windows Update; PendingFileRenameOperations len informatívne.
  - *Reštartovať*: `Win32ShutdownTracker` s komentárom do Event logu, potom čaká, kým server znova nabehne a beží CcmExec.
  - *SCCM scan*: Software Updates Scan + Deployment Evaluation Cycle.
- **Režim**: paralelne (limit N naraz) alebo postupne; voliteľne zastaviť pri prvej chybe; zrušenie úlohy.
- **Logy** v `%LOCALAPPDATA%\ServerUpdateManager\logs\`, export tabuľky do CSV.

## Ako to funguje

Jeden self-contained .exe (.NET 10, WPF). Na servery ide cez CIM nad WinRM (WS-Man), priamo na WMI triedy ConfigMgr klienta v `ROOT\ccm\ClientSDK`. Na serveroch sa nespúšťa žiadny skript, takže stačí PowerShell 5.1 a bežiaci WinRM.

WinRM: najprv HTTPS (5986), ak listener chýba alebo port neodpovedá, HTTP (5985) s Kerberos šifrovaním. Chyba certifikátu alebo prihlásenia sa neprepína na HTTP, ale zobrazí sa.

## Požiadavky

| Kde | Čo |
| --- | --- |
| Admin PC | Windows 10/11 alebo Server 2016+, x64, v doméne. Nič netreba inštalovať. |
| Servery | WinRM listener (HTTPS a/alebo HTTP), ConfigMgr klient, firewall otvorený z admin PC. |
| Účet | Lokálny admin na serveroch; bežný doménový účet stačí na čítanie AD. |
| Názvy | Servery sa oslovujú cez FQDN (Kerberos). |

Pri prvom spustení sa .exe rozbalí do `%TEMP%\.net\ServerUpdateManager\` (CIM knižnica je natívna a z balíka sa nedá načítať priamo). Ďalšie spustenia sú rýchle.

## Stiahnutie

Hotový `ServerUpdateManager.exe` a `Sign-Tool.ps1` sú v [Releases](https://github.com/JW-0042/server-update-manager/releases/latest), stiahnuť sa dajú aj bez prihlásenia na GitHub. Build v release je nepodpísaný, podpíšte ho podľa časti Podpísanie.

Nový release: na GitHube Releases → *Draft a new release* → nový tag `v0.1.0` na `main` → *Publish release*. Build potom do pár minút pripojí .exe a `Sign-Tool.ps1`. Funguje aj pushnutie tagu `v*` z príkazového riadku.

## Build

Build robí GitHub Actions (`.github/workflows/build.yml`) na `windows-latest`: testy, `dotnet publish` a artefakt `ServerUpdateManager-<commit>` s .exe, `Sign-Tool.ps1` a týmto README.

Lokálne (Windows alebo Linux s .NET 10 SDK):

```
dotnet test tests/ServerUpdateManager.Tests
dotnet publish src/ServerUpdateManager.App -c Release -o publish
```

## Podpísanie

Na PC s code-signing certifikátom dajte `Sign-Tool.ps1` vedľa `ServerUpdateManager.exe` a spustite:

```
powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1
```

Skript nájde platné code-signing certifikáty (CurrentUser\My, LocalMachine\My), pri viacerých ponúkne výber, podpíše SHA256 s časovou pečiatkou a podpis overí. Používa len vstavaný PowerShell 5.1.

## Štruktúra

| Priečinok | Obsah |
| --- | --- |
| `src/ServerUpdateManager.Core` | CIM remoting, AD vyhľadávanie, workflow inštalácie a reštartu, orchestrátor, úložisko |
| `src/ServerUpdateManager.App` | WPF GUI (MVVM, CommunityToolkit.Mvvm) |
| `tests/ServerUpdateManager.Tests` | Unit testy orchestrátora, workflow a LDAP filtra (bez reálnych serverov) |
| `tools/Sign-Tool.ps1` | Podpisovanie .exe na inom PC |
