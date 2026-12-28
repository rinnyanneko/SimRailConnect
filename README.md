# SimRailConnect.Mqtt

一個在遊戲外執行的 .NET 類別庫，連上 [SimRail](https://simrail.eu/) 官方內建的 MQTT broker，把各車型不同的 topic 和數值統一成相同的欄位和指令。

- 讀取：速度、走行距離、號誌、列車參數、遊戲時間、方向、門、煞車壓力、保安裝置狀態。
- 控制：牽引（0–1）、常用制動（0–1）、緊急制動、方向、開關門。
- 停車目標倒數（TASC 用）：呼叫端給一個距離，庫用走行距離倒數剩餘距離。
- 車型差異全部放在 JSON 車型表，新增車型不用改 C#。

目標框架 `net8.0`（`net9.0` 專案可以直接引用）。唯一的外部相依套件是 [MQTTnet](https://github.com/dotnet/MQTTnet)。第一個使用者是 [SR-ATS](https://github.com/rinnyanneko/SR-ATS)。

## 為什麼取代舊 mod

這個專案原本是 MelonLoader mod，在遊戲行程內透過 IL2CPP 讀取 Pyscreen 資料。SimRail 在 2026-11-19 的更新加入官方 MQTT（測試版）之後，舊做法不再有理由存在：

- **會讓遊戲崩潰**：已知情境是單機出生在月台、等車進站，列車接近時遊戲崩潰。原因推測是號誌掃描讀到還沒載入完成的 AI 列車。崩潰發生在原生記憶體層，`try/catch` 攔不住。
- **遊戲每次更新都要重新對 IL2CPP 欄位和陣列位置**，維護成本高。

新的庫完全在遊戲外執行，只透過 MQTT 溝通，不可能讓遊戲崩潰，也不依賴遊戲內部結構。

## 舊版在哪裡

舊 mod 保存在分支 [`legacy-melonloader`](../../tree/legacy-melonloader)，最後一個版本的 tag 是 `legacy-melonloader-final`。舊版授權 GPLv3，已停止開發。目前的 `main` 授權是 Apache 2.0。

## 遊戲設定

SimRail 的 MQTT broker 預設是關的：

1. 在 SimRail 開啟 **Options → Controls → External input**。
2. 改了設定之後要**重開 session**。
3. broker（`127.0.0.1:1883`，MQTT 3.1.1，沒有驗證）只在 session 中存在，主選單和車庫裡連不上。這是正常的，庫會每秒重試，不算錯誤。

建議使用端比遊戲先啟動並持續重連，這樣 session 開場時就已經連上，會收到完整的初始狀態。如果在 session 進行中才連上，而且車是停著的，像 CD163 的速度這類「只在變化時推送」的欄位，會一直是 `null`，直到車開始動。

## 安裝

套件發佈在自架的 Forgejo NuGet registry，不在 nuget.org。在專案（或方案）旁加一個 `nuget.config`：

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="mirukuneko" value="https://code.mirukuneko.cc/api/packages/mirukuneko/nuget/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="mirukuneko">
      <package pattern="SimRailConnect.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

這個來源不用登入就能讀取。然後：

```powershell
dotnet add package SimRailConnect.Mqtt
```

即時檢視工具 `srmqtt` 是 .NET tool：

```powershell
dotnet tool install --global SimRailConnect.Mqtt.Cli
srmqtt --unmapped
```

## 使用方式

```csharp
using SimRailConnect.Mqtt;
using SimRailConnect.Mqtt.Controls;

await using var client = new SimRailMqttClient(new SimRailMqttOptions
{
    Host = "127.0.0.1",
    Port = 1883,
    ClientId = "sr-ats",
});

client.StateChanged += (_, state) => { /* 在背景執行緒觸發 */ };
client.ConnectionChanged += (_, connection) => { /* 在背景執行緒觸發 */ };
await client.StartAsync(ct);                  // 嘗試連線一次，然後開始背景重連迴圈

TrainState state = client.Current;            // 不可變的快照，執行緒安全
double? kmh = state.SpeedKmh?.Value;          // null = 未知，不會是 0

if (client.Controls.Engage() == ControlResult.Ok)
{
    await client.Controls.SetTractionAsync(0.4);
    await client.Controls.SetBrakeAsync(0.0);
}
await client.Controls.EmergencyBrakeAsync(true);    // 不需要 Engage
await client.Controls.SetDirectionAsync(TrainDirection.Forward);
await client.Controls.SetDoorsAsync(DoorSide.Right, open: true);

if (client.Current.DistanceMeters is not null)      // TASC：停車目標
{
    client.StopTarget.Arm(distanceMeters: 350);
    double? remaining = client.Current.StopTarget?.RemainingMeters;
    client.StopTarget.Cancel();
}

float? raw = client.Raw.Get("physics_output_163/ed_pressure");  // 逃生門：直接讀原始 topic
```

這段範例由 `tests/SimRailConnect.Mqtt.Tests/ReadmeSampleTests.cs` 用假的傳輸層編譯並執行過。

### 語意

- **未知就是 `null`**：`TrainState` 的欄位未知時一律是 `null`，不會用 0 之類的值代替。速度還不知道時，使用端應該進入故障狀態。已知的值在斷線或換車之前都視為有效，欄位的時間戳只是「最後一次收到的時間」，不代表過期。斷線時所有欄位標為未知。
- **`TrainState.Connection`**：`Disconnected`、`Connecting`、`Connected`、`Ready`。`Ready` 表示已連線、已選定車型表（或確定是未知車型），而且拿到一份有 input 的 catalog。它不保證每個欄位都有值。
- **特殊值已轉換**：號誌沒有目標是 `null`、不限速是 `SignalInfo.IsUnlimited`、速限 0 是 `IsStop`。
- **控制權**：`SetTractionAsync` / `SetBrakeAsync` 要先 `Engage()`，否則回傳 `ControlResult.NotEngaged`，不會寫入。`ReleaseAsync()` 把牽引寫成 0、制動維持目前力道（不會突然鬆開），然後停止閉迴路。共用手柄（牽引和制動同一支）只有在目前是牽引時才寫回 0，制動中或從沒驅動過就不動它。斷線、換車、`DisposeAsync` 都等同釋放。呼叫 `Engage()` 會清掉之前的需求，不要拿它當 keepalive。
- **`ControlResult.NotConnected` 也表示「還沒辨識出車輛，稍後重試」**：除了沒有連線之外，連上 broker 之後（或換車之後）在選定車型表之前，所有控制指令都回傳 `NotConnected`，包括緊急制動。使用端要準備重試。
- **其他結果**：`Unsupported`（目前車型的對照表沒有這個指令，沒有寫入）、`EmergencyActive`（EB 鎖定或解除中，牽引和常用制動不寫入，需求也不會被記下）、`ParkingBrakeApplied`（車型表讀得到停車制動而且它是開著的：`SetTractionAsync` 大於 0 的牽引、`SetSpeedTargetAsync` 取整後不是停車的目標都不寫入、需求不記下；讀不到或還沒收到時不擋）。降低動力的指令**一律不擋**：`SetTractionAsync(0)`、取整成停車的目標、`CoastAsync` 都照常接受。
- **停車制動與牽引連鎖**（目前是 Impuls 36WEd）：Impuls 在停車制動開著時給牽引會鎖住牽引。另外，Impuls 的制動只有主控制器在「牽引 0%」（0.001）時才會緩解，空檔 0 會保持制動；而制動缸還有壓力時放到 0.001 會鎖住牽引，回空檔 0 才解開（使用者 2026-12-12 確認的操作：放 0.001 等制動缸歸零 → 回 0 → 推到要的牽引）。所以：
  - `TrainState.ParkingBrakeActive` 是停車制動狀態（車型表沒有這個讀值或還沒收到是 `null`）。開著時 `SetTractionAsync`（大於 0）回傳 `ParkingBrakeApplied`，`SetTractionAsync(0)` 照常接受並取代之前的需求。牽引中才拉上停車制動，庫**不會自己寫入**（控制只在明確呼叫時寫），由使用端處理。
  - 車型表的 `tractionInterlock` 是一段起步程序：牽引需求 > 0 時，制動缸壓力已知而且高於門檻（Impuls 0.1 bar）就寫 `releaseValue`（Impuls 0.001，緩解制動）；降到門檻以下後寫 `unlockValue`（Impuls 0，解鎖）並保持 `unlockMs`（500 ms），然後才寫入需求。起步時制動缸已經是 0、而且知道主控制器不在 0.001，就直接寫需求；主控制器位置未知或還在 0.001 時先回 0 解鎖。制動缸又升到門檻以上（例如有人加了制動）會從頭再跑一次。牽引需求 0 時照舊寫空檔 0（停著時保持制動）。制動需求永遠優先，EB 期間程序不寫任何東西。程序進行中的牽引**仍回傳 `Ok`**（需求有記下），要知道原因請看 `TrainState.BrakeCylinderBar`。**制動缸壓力還沒推送過時不擋**，直接寫需求，這時仍可能被鎖住。
- **按鈕在連線中斷時不會放開**：方向、門、EB 解除程序的按鈕和調速器的設定鍵都是「按下 → 按住 → 放開」三步。如果按住的期間連線中斷、換車或換車型表，放開值不會被寫入，按鈕可能留在按下的狀態。
- **緊急制動（EB）**：
  - `EmergencyBrakeAsync(true)` 不需要 `Engage()`，直接把 EB 手柄放到 EB 位置，**鎖定**：之後牽引和常用制動一律不寫入，避免蓋掉 EB。同時**切斷牽引**：每支有牽引功能的手柄都寫回運轉位置。
  - 只有 `EmergencyBrakeAsync(false)` 會解除，行進中也可以。大多數車型 EB 後要重新充風，所以解除會在背景執行車型表定義的**解除程序**（`TrainState.Emergency` = `Recovering`），完成後回到 `Off`，**牽引和制動需求都歸零**（`Engage` 狀態不變；EB 前的需求不會再寫入）。EB 期間呼叫 `SetTractionAsync` / `SetBrakeAsync` 回傳 `EmergencyActive`，需求不會被記下：**請在 `Emergency` 回到 `Off` 之後再設定需求**。`stepped` 制動閥（例如 CD163）解除後會自動緩解；這個緩解跨過 `Engage()` 繼續，直到完成（壓力接近 0 或緩解停滯）或呼叫 `SetBrakeAsync` 接手為止。程序逾時或失敗停在 `RecoveryFailed`，手柄寫回 EB（就算某個步驟已經動過它），可以再呼叫一次重試。
  - EB 的套用和解除都是明確的指令，**一律會寫入**：狀態是 `Off` 時呼叫 `EmergencyBrakeAsync(false)` 也會執行解除（重新連線或重啟後，遊戲裡的手柄可能還在 EB）。解除程序正在執行時再呼叫一次會回傳 `Ok`，不會重新開始。沒有 EB 對照的車型回傳 `Unsupported`。
  - 庫不判斷什麼時候可以解除，由使用端（保安裝置）決定。重新充風需要時間，解除後制動力不會馬上消失。
  - 狀態值：`Off`、`Active`、`Recovering`、`RecoveryFailed`。
- **車上調速器**（目前是 CD163）：車型表有調速器時 `HasSpeedRegulator` 是 `true`，改用目標速度駕駛，`SetTractionAsync` 回傳 `Unsupported`（`SetBrakeAsync` 和 EB 照舊）。這是能力判斷，不是車型判斷；沒連線或還沒選定車型表時是 `false`。

  ```csharp
  if (client.Controls.HasSpeedRegulator && client.Controls.Engage() == ControlResult.Ok)
  {
      await client.Controls.SetSpeedTargetAsync(80);   // 目標速度 km/h
      await client.Controls.CoastAsync();              // 滑行，目標不變
      double? target = client.Current.SpeedRegulator?.TargetKmh;  // 取整後的目標，沒有目標是 null
  }
  ```

  - 跟其他控制一樣要先 `Engage()`；沒有調速器回傳 `Unsupported`；目標是 NaN、無限大或負數會丟 `ArgumentOutOfRangeException`。
  - 目標**往下取整**到車型表的設定值（CD163 是 10 的倍數：75 → 70、5 → 0），寧可慢也不要超過要求。車型表的第一個設定值必須等於放開值（CD163 是 0），所以不會往上取整。目標 0 只把撥桿放到「停車」，不按設定鍵：行駛中這只會切斷牽引，車會滑行、**不會減速**，車上的設定速度也保持原值（2026-12-12 實車驗收確認）。要減速或停車請用 `SetBrakeAsync`。
  - 撥桿（停車／滑行／運轉／啟動）和設定鍵由控制迴圈自動寫入；因為讀不到車上目前的設定速度，設定鍵每隔幾秒會重按一次。**制動中撥桿放「停車」**：制動需求 > 0，或制動閥還在緩解（包括 EB 解除後）時都是，要求滑行也一樣；緩解結束（壓力降到目標，或停在 CD163 自動模式約 1.9 bar 的保持制動）才放「啟動」／「運轉」／「滑行」。原因：CD163 自動模式下，制動還在緩解時設定目標速度會鎖住牽引，要撥桿回到停車才會解開（2026-12-12 實車驗收）。
  - EB 或 `ReleaseAsync()` 會放開設定鍵、撥桿寫成「停車」，並清掉目標。有調速器的車型上，就算從沒用過調速器，EB 和 `ReleaseAsync()` 也一律把撥桿寫成「停車」。EB 中呼叫 `SetSpeedTargetAsync` 回傳 `EmergencyActive`，目標不會被記下；**EB 解除後撥桿維持「停車」，要重新呼叫 `SetSpeedTargetAsync` 或 `CoastAsync`**，撥桿才會再動。
  - `Engage()` 會清掉目標，但**不會停下調速器**：之後不再寫撥桿，撥桿留在原來的位置，車上調速器照舊運作。要停下請用 `SetSpeedTargetAsync(0)` 或 `ReleaseAsync()`。
  - `TrainState.SpeedRegulator` 在目前車型表有調速器時不是 `null`（快照裡的能力判斷）：`TargetKmh` 是取整後的目標（沒有目標是 `null`）、`IsCoasting` 是否要求滑行、`Active` 是車上調速器回報的開關狀態（讀值非 0 = `true`，還沒收到是 `null`）。
- **未對照到的指令**：回傳 `Unsupported`，不會默默不做。
- **釋放與關閉**：`StopAsync` 和 `DisposeAsync` 不會替使用端把制動放掉。

### 執行緒注意事項

`StateChanged` 和 `ConnectionChanged` 在背景執行緒觸發（MQTTnet 的接收執行緒，或庫自己的計時器），不是你的主執行緒。Godot 這類 UI／遊戲引擎要自己切回主執行緒：

```csharp
client.StateChanged += (_, state) => CallDeferred(nameof(ApplyState));
// ApplyState 內再讀 client.Current

// 或者不用事件，在 _Process 裡輪詢：
public override void _Process(double delta)
{
    var state = client.Current;   // 不可變快照，任何執行緒都能讀
}
```

控制指令（`SetTractionAsync` 等）可以從任何執行緒呼叫。牽引和制動的閉迴路在庫內部的計時器上執行，週期是 `SimRailMqttOptions.ControlInterval`（預設 100 ms）。

## 支援的車型

車型對照表是 JSON，格式、四種驅動方式和 EB 解除程序見 [`docs/profiles.md`](docs/profiles.md)。

| 車型 | `vehicle_designation` | 車型表 | 內容 |
| --- | --- | --- | --- |
| Impuls 36WEd | `36wed` | `impuls` | 速度（km/h）、里程（公尺）、制動缸、制動管、停車制動（開著時拒絕牽引；只在變化時推送、catalog 沒有目前值，所以第一次變化前是未知，未知不擋）；起步程序：制動缸 > 0.1 bar 時先寫 0.001 緩解，歸零後寫 0 保持 500 ms 解鎖，再推牽引；牽引和制動都用主控制器 `drive_handle`（制動是電制 0 到 -1）；EB = `drive_handle` -1.001，解除程序：主控制器回 0 → 按住 `unlock_brake_pipe` 直到 `brakepipelocked` 熄滅 → 等管壓 ≥ 4.7 bar |
| CD163 | `163` | `163` | 速度（車上速度表，整數 km/h、無條件捨去、只在變化時推送）、制動缸、制動管、調速器狀態；常用制動用制動閥 `main_brake`（閉迴路，滿制動約 6.75 bar，`SetBrake(1)` 直接全制動）；**牽引用車上調速器**（`SetSpeedTargetAsync` / `CoastAsync`，`SetTractionAsync` 回傳 `Unsupported`）；EB = `main_brake` 6，解除程序：推到鬆軔 3 → 等管壓 ≥ 4.8 bar → 回運轉 4 |
| 其他 | | `general` | 未知車型：只套用 `general.json`（號誌、時間、列車參數等），其餘欄位回報 `null`，控制指令回傳 `Unsupported`，`IsProfileKnown = false` |

Impuls 和 CD163 的車型表是 2026-12-12 在遊戲裡實測寫成的（結果見 [`docs/manual-test-checklist.md`](docs/manual-test-checklist.md)），每個值的來源寫在 JSON 的 `"$comment"` 裡。兩種車型的門和方向還沒實測，v1 回傳 `Unsupported`。

### 已知限制

- **CD163 讀不到停車制動**：停車制動按一下切換，沒有狀態 output；開著拉牽引只會拖著走、不會鎖。所以 CD163 沒有 `parkingBrakeActive`，`ParkingBrakeActive` 一律是 `null`，不會回傳 `ParkingBrakeApplied`。
- **庫不操作停車制動**：所有車型都不會替使用端放開或拉上停車制動。
- **Impuls 起步程序的門檻 0.1 bar 和 500 ms 沒有實測**：保守值。操作順序是使用者確認的，確切門檻和解鎖需要的時間未知。

- **CD163 停車或定速時速度未知**：`physics_output_163/speedometer` 只在數值變化時推送，catalog 裡也沒有它的目前值，而且沒有其他速度的 output。所以車停著或以固定速度行駛時，`SpeedKmh` 是 `null`（session 中途才連上時更明顯），直到速度改變為止。ATO 和 TASC **不能把 `null` 當成 0**（停著和定速都可能是 `null`），要當成「速度未知」處理。v1 不做推估；這是未解決的問題。

### 新增車型

不用改 C#：寫一個 JSON 檔，放進資料夾，用 `SimRailMqttOptions.ProfileDirectory` 指定（`srmqtt` 是 `--profiles <dir>`）。流程是先用 `srmqtt --unmapped` 看庫收到了什麼，再用 `tools/mqtt-probe` 確認 topic 和單位，最後寫 JSON。詳見 [`docs/profiles.md`](docs/profiles.md)。

## 命令列工具 srmqtt

```powershell
srmqtt [--host 127.0.0.1] [--port 1883] [--profiles <dir>] [--unmapped]
```

連上遊戲後即時顯示 `TrainState` 的所有欄位、來源 topic 和目前選到的車型表。`--unmapped` 另外列出有推送、但車型表沒用到的 topic。這個工具唯讀，不會寫入任何控制。

## 開發

```powershell
dotnet build SimRailConnect.sln
dotnet test
```

目錄結構：

```text
src/SimRailConnect.Mqtt/       類別庫，NuGet 套件 SimRailConnect.Mqtt
src/SimRailConnect.Mqtt.Cli/   srmqtt，dotnet tool
tests/SimRailConnect.Mqtt.Tests/  xUnit 測試（含用實測錄檔的重播測試，錄檔在 tests/fixtures/）
samples/SimRailConnect.Mqtt.Sample/  實機驗收用的小程式（連到 127.0.0.1:1883，狀態有變化時印出（最多每秒一次），從 stdin 讀控制指令）
tools/mqtt-probe/              實測用的 Python 探測腳本
docs/profiles.md               車型表格式和新增車型流程
```

推 `v*` tag 時，GitHub Actions 會建置、測試、打包，並把 `.nupkg` 當成 artifact 上傳。只有在 repo 設定了 secret `FORGEJO_NUGET_TOKEN` 時，才會推送到 Forgejo registry；沒有設定時只打包不推送。給 AI 代理的專案規則在 [`AGENTS.md`](AGENTS.md)。

## 授權

[Apache License 2.0](LICENSE)。舊 mod（分支 `legacy-melonloader`）維持 GPLv3。
