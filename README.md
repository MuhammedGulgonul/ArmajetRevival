# Armajet Revival (LAN / VPN Private Server & Client Mod)

**[English](#english) | [Türkçe](#türkçe)**

> Restore Armajet (Steam / Unity IL2CPP) for **Solo Offline**, **LAN**, and **VPN (Radmin VPN / ZeroTier / Hamachi)** multiplayer — complete with local/LAN authentication, asset/CDN serving, inventory/loadouts/armory/store persistence, parties, custom rooms, Survival, and multi-player Versus matches.

---

<a id="english"></a>
## English

### Overview & Components

| Folder | Description |
| :--- | :--- |
| `ArmajetServer/` | `.NET 8.0` ASP.NET Core backend server (`5050/TCP`). Handles accounts (`players.json`), loadouts/inventory, static game data (`StaticData.dat`), CDN asset serving (`StreamingAssets`), room directory, matchmaker tickets, and real-time Socket.IO party/notification hubs. |
| `ArmajetClientMod/` | `.NET 6.0` BepInEx 6 (IL2CPP) client plugin (`ArmajetRevival.dll`). Redirects API/CDN/WebSocket endpoints via `armajet_server.ini`, enables multi-client UDP hosting (`8` slots instead of `1` on UDP `7777`), fixes offline reachability/suspend checks, and repairs Armory/Store/Survival/Rewards flows. |
| `ArmajetLauncher/` | `.NET 8.0` Windows WPF one-click launcher & auto-updater (`ArmajetLauncher.exe`). Auto-detects Steam's Armajet folder, installs/updates BepInEx 6 + `ArmajetRevival.dll` from `ArmajetServer` (`/revival/status`, `/revival/files/*`), writes `armajet_server.ini`, and launches the game. |
| `configs/host/` | Clean template `armajet_server.ini` for the **Host** PC. |
| `configs/player/` | Clean template `armajet_server.ini` for **Normal Players (Clients)** joining a Host. |

---

### Host vs. Normal Player — Quick Comparison

| Requirement / Setting | Host (Server + Room Owner) | Normal Player (Client Joining Host) |
| :--- | :--- | :--- |
| Runs `ArmajetServer`? | **Yes** (`http://0.0.0.0:5050`) | **No** (connects to Host's server) |
| Needs `.NET 8 Runtime / SDK`? | **Yes** (to run `ArmajetServer`) | **No** (only if compiling from source) |
| Needs **BepInEx 6 IL2CPP** + `ArmajetRevival.dll`? | **Yes** | **Yes** |
| Config file to use | [`configs/host/armajet_server.ini`](configs/host/armajet_server.ini) | [`configs/player/armajet_server.ini`](configs/player/armajet_server.ini) |
| `ApiUrl` value | `http://127.0.0.1:5050/` | `http://YOUR_HOST_IP:5050/` *(replace with Host's LAN/VPN IP)* |
| `HostPublicIp` value | `AUTO` *(or Host's explicit LAN/VPN IP)* | Not needed |
| `RoomCode` value | `ARMA1` *(or custom 5-char code / `AUTO`)* | `AUTO` |
| Firewall / Ports to open | **5050/TCP** + **7777/UDP** *(inbound)* | None required *(allow `Armajet.exe` on VPN/LAN)* |

---

### Setup Guide — HOST (The Player Hosting `ArmajetServer` & Creating Matches)

Follow these steps **only on the Host PC**:

1. **Install Prerequisites**
   - Install **Armajet** on Steam.
   - Install **.NET 8.0 SDK** (or ASP.NET Core 8.0 Runtime if using prebuilt binaries).
   - If playing remotely with friends, connect everyone to the same virtual LAN (e.g., **Radmin VPN** or **ZeroTier**) or local LAN.
2. **Install BepInEx 6 (IL2CPP `win-x64`) into the Game Folder**
   - Download a **BepInEx 6 IL2CPP (`win-x64`)** build (`6.0.0-be` / Doorstop 4.x) and extract it into your Armajet root folder (where `Armajet.exe` is located).
   - Launch `Armajet.exe` once and close it so BepInEx generates `BepInEx\interop\*.dll`.
3. **Install the Client Mod (`ArmajetRevival.dll`)**
   - Build `ArmajetClientMod` (see [Build from Source](#build-from-source-english)) or take your compiled `ArmajetRevival.dll`.
   - Copy `ArmajetRevival.dll` into `<ArmajetFolder>\BepInEx\plugins\ArmajetRevival.dll`.
4. **Apply the Host Configuration**
   - Copy [`configs/host/armajet_server.ini`](configs/host/armajet_server.ini) into `<ArmajetFolder>\armajet_server.ini`.
   - Default Host settings:
     ```ini
     ApiUrl=http://127.0.0.1:5050/
     HostPublicIp=AUTO
     UdpPort=7777
     RoomCode=ARMA1
     ```
   - Keep `HostPublicIp=AUTO` (the mod automatically detects a `26.*` / Radmin VPN adapter first, otherwise your LAN IPv4), or replace `AUTO` with the specific IPv4 address your friends should reach.
5. **Open Firewall Ports on the Host PC**
   - Allow **TCP port `5050`** inbound (API, CDN, Party WebSocket, Room Portal).
   - Allow **UDP port `7777`** inbound (Netcode game traffic; if `7777` is busy, fallback range is `7777-7797/UDP`).
   - Also make sure **Radmin VPN** / LAN adapter is allowed in Windows Defender Firewall for `ArmajetServer` and `Armajet.exe`.
6. **Start `ArmajetServer` Before Launching the Game**
   - From `ArmajetServer\`:
     ```powershell
     dotnet run -c Release
     ```
   - If your Armajet folder is in a non-default location and `StaticData.dat` is not auto-detected, pass `--game-dir` or set `ARMAJET_DIR`:
     ```powershell
     dotnet run -c Release -- --game-dir "C:\Path\To\SteamLibrary\steamapps\common\Armajet"
     ```
   - Verify the console prints `Listening on: http://0.0.0.0:5050`, lists your VPN/LAN IPv4 address, and reports `StaticData` + `StreamingAssets` found.
7. **Launch `Armajet.exe` and Host a Match**
   - Start **Custom Game**, **Versus**, or **Survival** from the Host game client.
   - Your room automatically registers on `ArmajetServer` with your `RoomCode` (default `ARMA1`) and your Host IP + UDP port.

---

### Setup Guide — NORMAL PLAYER / CLIENT (Friends Joining a Host)

Follow these steps on **every friend's / non-host PC**:

1. **Connect to the Same Network**
   - Join the Host's LAN or virtual LAN (**Radmin VPN**, **ZeroTier**, etc.).
   - Ask the Host for their **VPN/LAN IPv4 address** (shown in Radmin VPN or in the Host's `ArmajetServer` console).
   - **You do NOT need `ArmajetServer` or `.NET 8`.**
2. **Install BepInEx 6 (IL2CPP `win-x64`) + `ArmajetRevival.dll`**
   - Extract BepInEx 6 IL2CPP (`win-x64`) into `<ArmajetFolder>\` (or extract the Host's shared client mod zip into the Armajet folder).
   - Ensure `<ArmajetFolder>\BepInEx\plugins\ArmajetRevival.dll` is present.
3. **Apply & Edit the Normal Player Configuration**
   - Copy [`configs/player/armajet_server.ini`](configs/player/armajet_server.ini) into `<ArmajetFolder>\armajet_server.ini`.
   - Open `<ArmajetFolder>\armajet_server.ini` and replace `YOUR_HOST_IP` with the **Host's actual LAN/VPN IP**:
     ```ini
     ApiUrl=http://YOUR_HOST_IP:5050/
     UdpPort=7777
     RoomCode=AUTO
     ```
4. **Launch `Armajet.exe` and Join**
   - Quick test in browser (optional): opening `http://YOUR_HOST_IP:5050/portal/servers` should return JSON (`[]` or active rooms), confirming port `5050/TCP` works.
   - Start **Armajet** through Steam or `Armajet.exe`.
   - Join the Host via:
     - **Custom Games -> Join Game -> Enter Room Code** (default `ARMA1`), **OR**
     - **Play (Versus / Survival)** *(auto-joins an open matching host room if available)*, **OR**
     - **Party** *(accept invite -> mark Ready -> Host starts the match)*.

> **Note — Solo / Offline Bot Mode:** If a Normal Player wants to play alone offline against bots (or solo Survival) when the Host is offline, run `ArmajetServer` locally and temporarily use the Host `armajet_server.ini` (`ApiUrl=http://127.0.0.1:5050/`).

---

### `armajet_server.ini` Reference

| Key | Used By | Default | Description |
| :--- | :--- | :--- | :--- |
| `ApiUrl` | Host & Player | `http://127.0.0.1:5050/` | Full base URL of `ArmajetServer`. Host uses `127.0.0.1`; Players use `http://YOUR_HOST_IP:5050/`. |
| `HostPublicIp` | Host only | `AUTO` | IPv4 advertised to remote friends for UDP match traffic. `AUTO` prioritizes Radmin VPN (`26.x.x.x` / `"Radmin"` interface), then local LAN IPv4. |
| `UdpPort` | Host | `7777` | Base UDP game port bound by `NetcodeIO.NET.Server` (`0.0.0.0:UdpPort..UdpPort+20`). |
| `RoomCode` | Host | `ARMA1` | 5-character custom room code registered on `/revival/host/register` (`AUTO` assigns `ARMA1` for UID `1001`, otherwise `RMxxx`). |
| `InputMode` | Host & Player | `AUTO` | Controls active input switching: `AUTO` (anti-flicker debounce preventing ghost controller/mouse bumps), `KEYBOARD` (lock KB+Mouse), or `GAMEPAD` (lock controller). |

> **Tip — Changing Server IP in `ArmajetLauncher.exe`:** Open the **Player (Join Server)** tab, enter any server IP/URL (e.g. `26.x.x.x` or `http://host:5050/`) into the **Server Address (IP or URL)** box, and click **Check** or **INSTALL & PLAY**. To distribute a pre-configured launcher for your server, place a `launcher_defaults.ini` (`DefaultServerUrl=http://YOUR_SERVER_IP:5050/`) next to `ArmajetLauncher.exe`.

---

<a id="build-from-source-english"></a>
### Build from Source

- **Requirements:** `.NET 8.0 SDK` (provides both `net8.0` and `net6.0` targeting). To compile `ArmajetClientMod`, Armajet must have BepInEx 6 IL2CPP initialized once so `BepInEx\interop\*.dll` exists.
- **Build `ArmajetServer`:**
  ```powershell
  dotnet build .\ArmajetServer\ArmajetServer.csproj -c Release
  ```
- **Build `ArmajetClientMod` (`ArmajetRevival.dll`):**
  Pass your Armajet install path via `-p:GameDir=...` (or set the `ARMAJET_DIR` environment variable):
  ```powershell
  dotnet build .\ArmajetClientMod\ArmajetClientMod.csproj -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\Armajet"
  ```
  Output binary: `ArmajetClientMod\bin\Release\net6.0\ArmajetRevival.dll`.
- **Publish standalone single-file `ArmajetLauncher.exe`:**
  ```powershell
  dotnet publish .\ArmajetLauncher\ArmajetLauncher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\dist\launcher
  ```
  Optional: place a `launcher_defaults.ini` (`DefaultServerUrl=http://YOUR_SERVER_IP:5050/`) next to `ArmajetLauncher.exe` so players don't have to type the server address manually. Server operators can also place `ArmajetRevival.dll` and `bepinex-pack.zip` inside `ArmajetServer\files\` for automatic over-the-air launcher updates.

---

### Player Data & `StaticData.dat`

- `ArmajetServer` auto-creates `players.json` next to `ArmajetServer.exe` on first startup (see [`ArmajetServer/players.example.json`](ArmajetServer/players.example.json) for format). Each player device is assigned a unique `UserId` (`1001`, `1002`, ...) automatically on login; `players.json` is ignored by `.gitignore` so personal account/device IDs are never pushed to GitHub.
- `ArmajetServer` automatically searches for `StaticData.dat` and `StreamingAssets` via `--game-dir`, `ARMAJET_DIR`, relative paths, Steam's default path, and `<Drive>:\SteamLibrary\steamapps\common\Armajet`. You can also copy `StaticData.dat` next to `ArmajetServer.exe` if hosting on a machine without the full game installed.

---

### Troubleshooting

- **Stuck on loading / login fails for Normal Player:**
  - Verify `ArmajetServer` is running on the Host PC.
  - Verify `ApiUrl=http://YOUR_HOST_IP:5050/` matches the Host's current VPN/LAN IP and **TCP `5050`** is allowed in Host Windows Firewall.
- **`Check Connection` / `Connection timed out` when joining Host match:**
  - Confirm **UDP `7777`** is open in Windows Firewall on the **Host PC** (`Netcode` traffic uses UDP, not TCP).
  - Verify `ArmajetServer` console shows `[Host Registered] Code=ARMA1 Addr=<CorrectHostVpnIP>:7777` (not `127.0.0.1:7777` and not a wrong virtual adapter IP like VirtualBox/WSL — if wrong, set `HostPublicIp=<CorrectHostVpnIP>` explicitly in the Host's `armajet_server.ini`).
  - Check `<ArmajetFolder>\BepInEx\LogOutput.log` for `[NetcodeServer]` / `[NetcodeClient]` / `[UDP]` entries.
- **Wrong VPN adapter or clock mismatch:**
  - Keep Windows system clocks reasonably synced; `ArmajetClientMod` also auto-compensates `ServerClockOffsetSeconds` using `/api/account/access` `current_time`.

---

<a id="türkçe"></a>
## Türkçe

### Genel Bakış ve Bileşenler

| Klasör | Açıklama |
| :--- | :--- |
| `ArmajetServer/` | `.NET 8.0` ASP.NET Core sunucusu (`5050/TCP`). Hesapları (`players.json`), ekipman/envanter/mağaza verilerini, statik oyun verisini (`StaticData.dat`), CDN dosyalarını (`StreamingAssets`), oda listesini, eşleştirmeyi ve Socket.IO parti sistemini yönetir. |
| `ArmajetClientMod/` | `.NET 6.0` BepInEx 6 (IL2CPP) istemci eklentisi (`ArmajetRevival.dll`). Oyunun API/CDN/WebSocket adreslerini `armajet_server.ini` üzerinden yönlendirir, çok oyunculu yerel/LAN sunucu açmayı aktif eder (`1` slot yerine `8` slot, UDP `7777`), çevrimdışı ağ/odak kopma kontrollerini düzeltir ve Armory/Store/Survival/Rewards ekranlarını onarır. |
| `ArmajetLauncher/` | `.NET 8.0` Windows WPF tek tık başlatıcı ve otomatik güncelleyici (`ArmajetLauncher.exe`). Steam'deki Armajet klasörünü otomatik bulur, BepInEx 6 + `ArmajetRevival.dll` kurulumunu/güncellemesini `ArmajetServer` (`/revival/status`, `/revival/files/*`) üzerinden yapar, `armajet_server.ini` yazar ve oyunu başlatır. |
| `configs/host/` | **Host (Odayı ve Sunucuyu Açan)** için hazır şablon `armajet_server.ini` dosyası. |
| `configs/player/` | **Normal Oyuncu (İstemci / Arkadaşlar)** için hazır şablon `armajet_server.ini` dosyası. |

---

### Host ve Normal Oyuncu — Hızlı Karşılaştırma

| Gereksinim / Ayar | Host (Sunucuyu ve Maçı Kuran Kişi) | Normal Oyuncu (Host'a Katılan Arkadaş) |
| :--- | :--- | :--- |
| `ArmajetServer` çalıştırır mı? | **Evet** (`http://0.0.0.0:5050`) | **Hayır** (Host'un sunucusuna bağlanır) |
| `.NET 8 Runtime / SDK` gerekir mi? | **Evet** (`ArmajetServer` için) | **Hayır** (yalnızca kaynak koddan derlenecekse) |
| **BepInEx 6 IL2CPP** + `ArmajetRevival.dll` gerekir mi? | **Evet** | **Evet** |
| Kullanılacak ayar şablonu | [`configs/host/armajet_server.ini`](configs/host/armajet_server.ini) | [`configs/player/armajet_server.ini`](configs/player/armajet_server.ini) |
| `ApiUrl` ayarı | `http://127.0.0.1:5050/` | `http://YOUR_HOST_IP:5050/` *(Host'un VPN/LAN IP'si yazılır)* |
| `HostPublicIp` ayarı | `AUTO` *(veya Host'un VPN/LAN IP'si)* | Gerekmez |
| `RoomCode` ayarı | `ARMA1` *(veya özel 5 haneli kod / `AUTO`)* | `AUTO` |
| Güvenlik Duvarı / Port izni | **5050/TCP** + **7777/UDP** *(gelen bağlantı)* | Ek port açmak gerekmez *(VPN/LAN izni yeterli)* |

---

### Kurulum Rehberi — HOST (Sunucuyu Çalıştıracak ve Maçı Açacak Kişi)

Bu adımlar **yalnızca Host bilgisayarında** uygulanır:

1. **Gereksinimleri Hazırlayın**
   - Steam üzerinden **Armajet** oyununu kurun.
   - **.NET 8.0 SDK** kurun (hazır `.exe` çalıştırılacaksa ASP.NET Core 8.0 Runtime yeterlidir).
   - Uzaktaki arkadaşlarınızla oynayacaksanız tüm oyuncular aynı sanal ağa (**Radmin VPN**, **ZeroTier** vb.) veya aynı yerel ağa (LAN) bağlanmalıdır.
2. **Oyun Klasörüne BepInEx 6 (IL2CPP `win-x64`) Kurun**
   - **BepInEx 6 IL2CPP (`win-x64`)** (`6.0.0-be` / Doorstop 4.x) sürümünü indirip `Armajet.exe` dosyasının bulunduğu ana oyun klasörüne çıkartın.
   - `BepInEx\interop\*.dll` dosyalarının oluşması için oyunu bir kez açıp kapatın.
3. **İstemci Modunu (`ArmajetRevival.dll`) Kurun**
   - `ArmajetClientMod` projesini derleyin (bkz. [Kaynak Koddan Derleme](#build-from-source-turkish)) veya derlenmiş `ArmajetRevival.dll` dosyasını alın.
   - `ArmajetRevival.dll` dosyasını `<ArmajetKlasörü>\BepInEx\plugins\ArmajetRevival.dll` yoluna kopyalayın.
4. **Host Ayar Dosyasını Oluşturun**
   - [`configs/host/armajet_server.ini`](configs/host/armajet_server.ini) dosyasını `<ArmajetKlasörü>\armajet_server.ini` olarak kopyalayın.
   - Varsayılan Host içeriği:
     ```ini
     ApiUrl=http://127.0.0.1:5050/
     HostPublicIp=AUTO
     UdpPort=7777
     RoomCode=ARMA1
     ```
   - `HostPublicIp=AUTO` bırakıldığında mod öncelikle Radmin VPN (`26.*` / `"Radmin"`) ağını, yoksa yerel LAN IPv4 adresinizi otomatik algılar. Yanlış bir sanal adaptör seçilirse `AUTO` yerine kendi VPN/LAN IP adresinizi elle yazabilirsiniz.
5. **Host Güvenlik Duvarı (Firewall) Portlarını Açın**
   - Windows Defender Güvenlik Duvarı'nda gelen bağlantılar için **TCP `5050`** portuna izin verin (API, CDN, Parti, Oda listesi).
   - Gelen bağlantılar için **UDP `7777`** portuna izin verin (oyun içi Netcode trafiği; port doluysa `7777-7797/UDP` aralığı kullanılır).
   - Radmin VPN / LAN ağı üzerinde `ArmajetServer` ve `Armajet.exe` uygulamalarının engellenmediğinden emin olun.
6. **Oyundan Önce `ArmajetServer` Sunucusunu Başlatın**
   - `ArmajetServer\` klasöründe şu komutu çalıştırın:
     ```powershell
     dotnet run -c Release
     ```
   - Oyununuz farklı bir klasördeyse ve `StaticData.dat` otomatik bulunamazsa `--game-dir` parametresini verin veya `ARMAJET_DIR` ortam değişkenini ayarlayın:
     ```powershell
     dotnet run -c Release -- --game-dir "C:\Oyunlar\SteamLibrary\steamapps\common\Armajet"
     ```
   - Konsolda `Listening on: http://0.0.0.0:5050`, VPN/LAN IPv4 adresiniz ve `StaticData` / `StreamingAssets` bulundu satırları görünmelidir.
7. **`Armajet.exe` Başlatın ve Oda Kurun**
   - Oyuna girip **Custom Game**, **Versus** veya **Survival** başlatın.
   - Oda otomatik olarak `ArmajetServer` üzerine kaydedilir (`RoomCode`, varsayılan `ARMA1`).

---

### Kurulum Rehberi — NORMAL OYUNCU / İSTEMCİ (Host'a Bağlanan Arkadaşlar)

Bu adımlar **Host dışındaki her arkadaşın bilgisayarında** uygulanır:

1. **Aynı Ağa Bağlanın**
   - Host ile aynı **Radmin VPN / ZeroTier** ağına veya aynı yerel ağa (LAN) katılın.
   - Host'tan kendi **VPN/LAN IPv4 adresini** alın (Radmin VPN penceresinde veya Host'un `ArmajetServer` konsolunda görünür).
   - **Normal oyuncuların `ArmajetServer` veya `.NET 8` kurmasına GEREK YOKTUR.**
2. **BepInEx 6 (IL2CPP `win-x64`) ve `ArmajetRevival.dll` Kurun**
   - `BepInEx 6 IL2CPP (win-x64)` dosyalarını `<ArmajetKlasörü>\` içine atın (veya Host'un hazırladığı istemci kurulum paketini oyun klasörüne çıkartın).
   - `<ArmajetKlasörü>\BepInEx\plugins\ArmajetRevival.dll` dosyasının yerinde olduğundan emin olun.
3. **Normal Oyuncu Ayar Dosyasını Düzenleyin**
   - [`configs/player/armajet_server.ini`](configs/player/armajet_server.ini) dosyasını `<ArmajetKlasörü>\armajet_server.ini` olarak kopyalayın.
   - Dosyayı açıp `YOUR_HOST_IP` kısmını **Host'un gerçek VPN/LAN IP adresiyle** değiştirin:
     ```ini
     ApiUrl=http://YOUR_HOST_IP:5050/
     UdpPort=7777
     RoomCode=AUTO
     ```
4. **Oyunu Açın ve Host'a Katılın**
   - İsteğe bağlı bağlantı testi: Tarayıcıda `http://YOUR_HOST_IP:5050/portal/servers` adresini açtığınızda JSON yanıtı (`[]` veya aktif odalar) geliyorsa `5050/TCP` bağlantısı çalışıyor demektir.
   - Steam veya `Armajet.exe` üzerinden oyunu başlatın.
   - Maça katılmak için:
     - **Custom Games -> Join Game -> Oda Kodu** (Host varsayılan kodu: `ARMA1`), **VEYA**
     - **Play (Versus / Survival)** *(uygun açık oda varsa otomatik olarak Host odasına bağlanır)*, **VEYA**
     - **Party** *(Host davetini kabul edip Ready basın -> Host maçı başlatsın)*.

> **Not — Tek Başına Botlarla / Çevrimdışı Oynamak İçin:** Host kapalıyken kendi bilgisayarınızda tek başınıza botlara karşı veya Survival oynamak isterseniz, kendi bilgisayarınızda `ArmajetServer` çalıştırıp Host şablonunu (`ApiUrl=http://127.0.0.1:5050/`) kullanabilirsiniz.

---

### `armajet_server.ini` Ayarları

| Anahtar | Kim Kullanır? | Varsayılan | Açıklama |
| :--- | :--- | :--- | :--- |
| `ApiUrl` | Host & Normal Oyuncu | `http://127.0.0.1:5050/` | `ArmajetServer` adresi. Host kendinde `127.0.0.1`, Normal Oyuncu `http://YOUR_HOST_IP:5050/` kullanır. |
| `HostPublicIp` | Sadece Host | `AUTO` | Uzaktaki arkadaşların UDP oyun bağlantısı kuracağı Host IP adresi. `AUTO` ayarı önce Radmin VPN (`26.x.x.x` / `"Radmin"`), yoksa yerel LAN IP'sini seçer. |
| `UdpPort` | Host | `7777` | `NetcodeIO.NET.Server` tarafından dinlenen başlangıç UDP portu (`0.0.0.0:UdpPort..UdpPort+20`). |
| `RoomCode` | Host | `ARMA1` | `/revival/host/register` için 5 karakterlik oda kodu (`AUTO` seçilirse UID `1001` için `ARMA1`, diğerleri için `RMxxx` atanır). |
| `InputMode` | Host & Normal Oyuncu | `AUTO` | Giriş cihazı kilidi: `AUTO` (hayalet kol/fare dokunuşu titremesini önler), `KEYBOARD` (yalnızca klavye+fare), `GAMEPAD` (yalnızca oyun kolu). |

> **İpucu — Launcher Üzerinden IP Değiştirme:** `ArmajetLauncher.exe` açıldığında **Player (Join Server)** sekmesindeki **Server Address (IP or URL)** kutusuna bağlanmak istediğiniz sunucu IP'sini/adresini yazıp **Check** veya **INSTALL & PLAY** demeniz yeterlidir (port yazılmazsa `:5050` otomatik eklenir). Kendi sunucunuz için hazır paket dağıtıyorsanız `ArmajetLauncher.exe` yanına `launcher_defaults.ini` (`DefaultServerUrl=http://SUNUCU_IP:5050/`) koyabilirsiniz.

---

<a id="build-from-source-turkish"></a>
### Kaynak Koddan Derleme

- **Gereksinim:** `.NET 8.0 SDK`. `ArmajetClientMod` derlenmeden önce oyun klasöründe BepInEx 6 IL2CPP bir kez çalıştırılmış ve `BepInEx\interop\*.dll` oluşturulmuş olmalıdır.
- **`ArmajetServer` Derleme:**
  ```powershell
  dotnet build .\ArmajetServer\ArmajetServer.csproj -c Release
  ```
- **`ArmajetClientMod` (`ArmajetRevival.dll`) Derleme:**
  Oyun klasörünüzü `-p:GameDir=...` ile verin (veya `ARMAJET_DIR` ortam değişkenini tanımlayın):
  ```powershell
  dotnet build .\ArmajetClientMod\ArmajetClientMod.csproj -c Release -p:GameDir="C:\Program Files (x86)\Steam\steamapps\common\Armajet"
  ```
  Çıktı dosyası: `ArmajetClientMod\bin\Release\net6.0\ArmajetRevival.dll`.
- **Tek Dosya `ArmajetLauncher.exe` Paketleme:**
  ```powershell
  dotnet publish .\ArmajetLauncher\ArmajetLauncher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\dist\launcher
  ```
  İsteğe bağlı olarak `ArmajetLauncher.exe` yanına `launcher_defaults.ini` (`DefaultServerUrl=http://SUNUCU_IP:5050/`) koyarak arkadaşların sunucu adresi yazmadan direkt bağlanmasını sağlayabilirsiniz. Sunucu tarafında `ArmajetServer\files\` içine `ArmajetRevival.dll` ve `bepinex-pack.zip` konduğunda launcher otomatik indirip günceller.

---

### Oyuncu Verileri ve `StaticData.dat`

- `ArmajetServer` ilk açılışta kendi klasöründe `players.json` dosyasını otomatik oluşturur (örnek yapı için [`ArmajetServer/players.example.json`](ArmajetServer/players.example.json)). Giriş yapan her yeni cihaza otomatik benzersiz `UserId` (`1001`, `1002`, ...) atanır. `players.json` `.gitignore` ile hariç tutulmuştur; kişisel cihaz kimlikleri GitHub'a yüklenmez.
- `ArmajetServer`, `StaticData.dat` ve `StreamingAssets` klasörlerini `--game-dir`, `ARMAJET_DIR`, göreli klasörler, varsayılan Steam yolu ve tüm disklerdeki `SteamLibrary\steamapps\common\Armajet` yolları üzerinden otomatik arar.

---

### Sorun Giderme

- **Normal oyuncuda giriş ekranında kalıyor / sunucuya bağlanamıyor:**
  - Host bilgisayarda `ArmajetServer` açık mı kontrol edin.
  - Oyuncunun `armajet_server.ini` dosyasındaki `ApiUrl=http://YOUR_HOST_IP:5050/` adresinin Host'un güncel VPN/LAN IP'siyle birebir aynı olduğunu ve Host Güvenlik Duvarında **TCP `5050`** izninin açık olduğunu doğrulayın.
- **Maça girerken `Check Connection` veya `Connection timed out` hatası veriyor:**
  - **Host bilgisayarında** Windows Güvenlik Duvarında **UDP `7777`** portunun açık olduğundan emin olun.
  - Host'taki `ArmajetServer` konsolunda `[Host Registered] Code=ARMA1 Addr=<DogruVpnIp>:7777` satırının göründüğünü doğrulayın. Eğer `127.0.0.1:7777` veya VirtualBox/WSL gibi yanlış bir IP seçilmişse Host'un `armajet_server.ini` dosyasında `HostPublicIp=<DogruVpnIp>` şeklinde elle belirtin.
  - Detaylı bağlantı teşhisi için `<ArmajetKlasörü>\BepInEx\LogOutput.log` dosyasındaki `[NetcodeServer]`, `[NetcodeClient]` ve `[UDP]` loglarını inceleyin.
