# Repository Guidelines

SimRailConnect.Mqtt 是一個 net8.0 類別庫，連 SimRail 官方內建的 MQTT broker，把各車型的資料和控制統一成相同的欄位和指令。舊的 MelonLoader mod 已停止開發，保存在分支 `legacy-melonloader`（tag `legacy-melonloader-final`，GPLv3）；不要把舊 mod 的程式碼帶回 `main`。設計文件是 `docs/superpowers/specs/2026-12-11-simrail-mqtt-library-design.md`，行為以它為準。

## 專案結構

- `src/SimRailConnect.Mqtt/`：類別庫，NuGet 套件 `SimRailConnect.Mqtt`。`Profiles/Data/*.json` 是內嵌的車型表，`Profiles/profile.schema.json` 是格式定義。
- `src/SimRailConnect.Mqtt.Cli/`：`srmqtt`，唯讀的即時檢視 dotnet tool。
- `tests/SimRailConnect.Mqtt.Tests/`：xUnit 測試。`tests/fixtures/*.jsonl` 是實測錄檔，供重播測試。
- `tools/mqtt-probe/`：實測用的 Python 探測腳本（只放探測工具，不放函式庫邏輯）。
- `docs/profiles.md`：車型表格式和新增車型流程。

## 建置與測試

```powershell
dotnet build SimRailConnect.sln
dotnet test
dotnet pack -c Release -p:Version=0.1.0 -o artifacts   # 只在本機檢查套件中繼資料，不要推送
```

`Directory.Build.props` 開了 `TreatWarningsAsErrors`、`Nullable`，`ImplicitUsings` 是關的（要自己寫 `using`），`LangVersion` 12。CI 在 `.github/workflows/build.yml`（每個 PR，以及推送到 `dev`、`main`）和 `release.yml`（推 `v*` tag）。改了打包設定，用 `bash .github/scripts/check-packages.sh artifacts` 在本機檢查套件裝得起來。

## 程式碼風格

- C#，四個空白縮排，大括號換行規則沿用既有檔案，命名用 PascalCase（私有欄位 camelCase）。
- **每個新的 `.cs` 檔案開頭**都要有：

  ```csharp
  // SPDX-License-Identifier: Apache-2.0
  // Copyright (c) 2026 rinnyanneko
  ```

- 公開 API 加 XML 文件註解。唯一的外部相依套件是 MQTTnet，不要隨意新增相依。
- 文件的敘述用繁體中文，程式碼、識別字、commit 訊息用英文。

## Global Constraints（重點）

- **不得在遊戲行程內執行任何程式碼**：庫只透過 MQTT 溝通，不 hook、不注入、不讀遊戲記憶體。
- **車型差異只能放在 JSON 車型表**：不得在 C# 裡寫車型判斷（`if (designation == "163")` 這類）。支援新車型只能新增或修改 JSON，必要時擴充驅動方式（`range`、`positions`、`stepped`、按鈕）。
- **未知就是 `null`**：未知或過期的值不得當成真實值回報（例如速度未知時回報 0）。斷線時所有欄位標為未知。
- **只有呼叫端明確呼叫控制 API 時才寫入**任何控制 topic。`EmergencyBrakeAsync(true)` 不需要 `Engage()`，直接寫入、不經過閉迴路；EB 一旦鎖定，牽引和常用制動不得寫入。
- 寫入是 4 bytes little-endian float32，不加型別 byte（加了會被遊戲忽略）。按鈕透過 MQTT 寫入不會自己彈回，一定要寫放開值。
- `ControlResult.NotConnected` 也代表「還沒辨識出車輛」；不得默默忽略未對照到的指令，要回傳 `Unsupported`。
- 事件在背景執行緒觸發；`TrainState` 是不可變快照。
- 授權是 Apache 2.0（`LICENSE`）。`tools/mqtt-probe/*.py` 也是 Apache-2.0，標頭用 `SPDX-License-Identifier: Apache-2.0` 和 `Copyright (c) 2026 rinnyanneko`。

## 測試

- 單元測試和重播測試用 `FakeTransport` 與 `FakeTimeProvider`，不連真的 broker。
- 改了公開 API 的用法，要同步更新 README 範例和 `ReadmeSampleTests`。
- 實機驗證（連真的遊戲）只能手動做，用 `srmqtt` 檢視；對遊戲寫入控制只在單機或私人 session、列車靜止時測試。

## 發佈

- 推 `v*` tag 會觸發 `release.yml`：先跑完整的 `build.yml`，再發佈同一份套件，並建立 GitHub Release。正式版的 tag 必須在 `main`，預先發行版（`v1.2.3-beta.1`）可以在 `dev`。只有 secret `FORGEJO_NUGET_TOKEN` 有設定時才推送到 `https://code.mirukuneko.cc/api/packages/mirukuneko/nuget/index.json`。不使用 nuget.org。
- 不要 commit 任何 token 或金鑰，也不要自己建立 token。

## Commit 與 PR

訊息用簡短、祈使句的英文（例如 `add profile loader`），一個 commit 專注一個子系統。PR 要寫摘要、影響的部分和手動測試步驟。
