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

建議使用端比遊戲先啟動並持續重連，這樣 session 開場時就已經連上，會收到完整的初始狀態。如果在 session 進行中才連上，速度、號誌和手柄位置馬上就有值，但車上的 output（制動缸、制動管、停車制動、方向燈、里程）只在變化時推送，第一次變化前是 `null`。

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
- **控制權**：`SetTractionAsync` / `SetBrakeAsync` 要先 `Engage()`，否則回傳 `ControlResult.NotEngaged`，不會寫入。`ReleaseAsync()` 把牽引寫成 0、制動維持目前力道（不會突然鬆開），然後停止閉迴路。共用手柄（牽引和制動同一支）只有在目前是牽引時才寫回 0；制動中不會鬆開（Elf 這種階梯式手柄寫成「保持」，其他的不動），從沒驅動過就不動它。斷線、換車、重新開始任務、`DisposeAsync` 都等同釋放。重新開始任務時連線不會中斷，遊戲也不會重新推送車型，所以庫在 `Ready` 時每 `SimRailMqttOptions.CatalogPollInterval`（預設 5 秒）查一次 catalog（唯讀），發現車不見了就清掉狀態。呼叫 `Engage()` 會清掉之前的需求，不要拿它當 keepalive。
- **牽引和制動互相獨立**：制動需求優先，牽引需求會被記住。`SetBrakeAsync(0)` 之後，之前的牽引需求會繼續，要保持停車請先 `SetTractionAsync(0)`。反過來，`SetTractionAsync` 不會替你緩解制動閥，起步前要呼叫 `SetBrakeAsync(0)`（剛載入的列車通常是制動狀態）。
- **最後一個動作算數**：遊戲不會推送玩家手動操作的手柄位置，庫也不會重送沒有改變的需求，所以手動移動手柄後會停在那裡，直到需求改變。
- **`ControlResult.NotConnected` 也表示「還沒辨識出車輛，稍後重試」**：除了沒有連線之外，連上 broker 之後（或換車之後）在選定車型表之前，所有控制指令都回傳 `NotConnected`，包括緊急制動。使用端要準備重試。
- **其他結果**：`Unsupported`（目前車型的對照表沒有這個指令，沒有寫入）、`EmergencyActive`（EB 鎖定或解除中，牽引和常用制動不寫入，需求也不會被記下）、`ParkingBrakeApplied`（車型表讀得到停車制動而且它是開著的：`SetTractionAsync` 大於 0 的牽引、`SetSpeedTargetAsync` 取整後不是停車的目標都不寫入、需求不記下；讀不到或還沒收到時不擋）。降低動力的指令**一律不擋**：`SetTractionAsync(0)`、取整成停車的目標、`CoastAsync` 都照常接受。
- **停車制動**：`TrainState.ParkingBrakeActive` 是停車制動狀態（車型表沒有這個讀值或還沒收到是 `null`）。開著時 `SetTractionAsync`（大於 0）回傳 `ParkingBrakeApplied`，因為在 Impuls 和 ED250 上這樣給牽引會鎖住牽引；`SetTractionAsync(0)` 照常接受並取代之前的需求。牽引中才拉上停車制動，庫**不會自己寫入**（控制只在明確呼叫時寫），由使用端處理。
- **起步程序**：有些車型制動還沒緩解就給牽引會鎖住，有些的線路接觸器只在第 1 檔閉合。車型表的 `tractionInterlock` 描述這段程序，`SetTractionAsync` 會自動執行：先等制動缸降到門檻以下、電制結束，再解鎖，最後才寫入需求。等待期間回傳值仍是 `Ok`，但還沒有動力。Traxx 等得最久：高速制動後約 28 秒（車輛的電制要 17 秒才消退，之後還要再等 10 秒），全制動停車後約 60 秒（制動缸排氣慢）。各車型的數值見 [`docs/profiles.md`](docs/profiles.md#tractioninterlock牽引連鎖選填)。
  - 程序進行中的牽引**仍回傳 `Ok`**（需求有記下），可能要等十幾秒車才會動，原因請看 `TrainState.BrakeCylinderBar`。
  - 制動缸又升到門檻以上會從頭再跑一次。制動需求永遠優先，EB 期間程序不寫任何東西。
  - **制動缸壓力還沒推送過時不擋**，這時仍可能被鎖住。
  - 牽引被鎖住時，庫不會偵測，也不會自動處理；使用端可以用「有牽引需求、制動缸是 0、速度不變」判斷，再用 `SetTractionAsync(0)` 重來一次。
- **按鈕在連線中斷時不會放開**：方向、門、EB 解除程序的按鈕和調速器的設定鍵都是「按下 → 按住 → 放開」三步。如果按住的期間連線中斷、換車或換車型表，放開值不會被寫入，按鈕可能留在按下的狀態。
- **緊急制動（EB）**：
  - `EmergencyBrakeAsync(true)` 不需要 `Engage()`，直接把 EB 手柄放到 EB 位置，**鎖定**：之後牽引和常用制動一律不寫入，避免蓋掉 EB。同時**切斷牽引**：每支有牽引功能的手柄都寫回運轉位置。
  - 只有 `EmergencyBrakeAsync(false)` 會解除，行進中也可以。大多數車型 EB 後要重新充風，所以解除會在背景執行車型表定義的**解除程序**（`TrainState.Emergency` = `Recovering`），完成後回到 `Off`，**牽引和制動需求都歸零**（`Engage` 狀態不變；EB 前的需求不會再寫入）。EB 期間呼叫 `SetTractionAsync` / `SetBrakeAsync` 回傳 `EmergencyActive`，需求不會被記下：**請在 `Emergency` 回到 `Off` 之後再設定需求**。`stepped` 制動閥（例如 CD163）解除後會自動緩解；這個緩解跨過 `Engage()` 繼續，直到完成（壓力接近 0 或緩解停滯）或呼叫 `SetBrakeAsync` 接手為止。程序逾時或失敗停在 `RecoveryFailed`，手柄寫回 EB（就算某個步驟已經動過它），可以再呼叫一次重試。
  - EB 的套用和解除都是明確的指令，**一律會寫入**：狀態是 `Off` 時呼叫 `EmergencyBrakeAsync(false)` 也會執行解除（重新連線或重啟後，遊戲裡的手柄可能還在 EB）。解除程序正在執行時再呼叫一次會回傳 `Ok`，不會重新開始。沒有 EB 對照的車型回傳 `Unsupported`。
  - 庫不判斷什麼時候可以解除，由使用端（保安裝置）決定。重新充風需要時間，解除後制動力不會馬上消失。
  - **解除需要的時間差很多**：多數車型幾秒到二十秒，**EU07、EP08、ET22 大約 45 秒**（充風後還要按住緩解按鈕，機車的控制風缸才會充滿，不然之後的常用制動沒有力）。這段時間 `SetBrakeAsync` 回傳 `EmergencyActive`。
  - EU07、EP08 的 SHP 或警醒裝置觸發時，制動管不會充風，司機要先確認，解除程序才能完成（否則逾時，停在 `RecoveryFailed`）。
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
  - 撥桿（停車／滑行／運轉／啟動）和設定鍵由控制迴圈自動寫入；因為讀不到車上目前的設定速度，設定鍵每隔幾秒會重按一次。**制動中撥桿放「停車」**：制動需求 > 0，或制動閥還在緩解（包括 EB 解除後）時都是，要求滑行也一樣；緩解結束（壓力降到目標，或停在 CD163 自動模式約 1.9 bar 的保持制動）才放「啟動」／「運轉」／「滑行」。原因：CD163 自動模式下，制動還在緩解時設定目標速度會鎖住牽引，要撥桿回到停車才會解開（2026-12-12 實車驗收）。撥桿放過「停車」之後，不管速度多少都會先放「啟動」6 秒再放「運轉」，因為 CD163 直接從停車到運轉不會有動力（2026-12-28 實測）。
  - EB 或 `ReleaseAsync()` 會放開設定鍵、撥桿寫成「停車」，並清掉目標。有調速器的車型上，就算從沒用過調速器，EB 和 `ReleaseAsync()` 也一律把撥桿寫成「停車」。EB 中呼叫 `SetSpeedTargetAsync` 回傳 `EmergencyActive`，目標不會被記下；**EB 解除後撥桿維持「停車」，要重新呼叫 `SetSpeedTargetAsync` 或 `CoastAsync`**，撥桿才會再動。
  - `Engage()` 會清掉目標，但**不會停下調速器**：之後不再寫撥桿，撥桿留在原來的位置，車上調速器照舊運作。要停下請用 `SetSpeedTargetAsync(0)` 或 `ReleaseAsync()`。
  - `TrainState.SpeedRegulator` 在目前車型表有調速器時不是 `null`（快照裡的能力判斷）：`TargetKmh` 是取整後的目標（沒有目標是 `null`）、`IsCoasting` 是否要求滑行、`Active` 是車上調速器回報的開關狀態（讀值非 0 = `true`，還沒收到是 `null`）。
- **未對照到的指令**：回傳 `Unsupported`，不會默默不做。
- **釋放與關閉**：`StopAsync` 和 `DisposeAsync` 不會替使用端把制動放掉；EB 解除到一半時停止，會放開按住的按鈕並把 EB 寫回去。`StopAsync` 會等進行中的工作結束，所以在事件裡可以 `await` 它，但不要用 `.Wait()` 卡住。

### 執行緒注意事項

`StateChanged` 和 `ConnectionChanged` 在背景執行緒觸發（MQTTnet 的接收執行緒，或庫自己的計時器），不是你的主執行緒。事件依狀態的先後一個一個觸發，所以處理函式要快點返回，不然後面的事件都會等它。Godot 這類 UI／遊戲引擎要自己切回主執行緒：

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

| 車型 | 車型表 | 牽引 | 常用制動 | 方向 | EB 解除 | 實測的車 |
| --- | --- | --- | --- | --- | --- | --- |
| Impuls 36WEd、EN98A（36WEa、37WEa） | `impuls` | 主控制器，連續 | 主控制器的電制 | 有 | 按住解鎖按鈕，約 3–6 秒 | 36wed-001、EN98A-004、EN98A-006 |
| CD163 | `163` | 車上調速器（`SetSpeedTargetAsync`） | 制動閥，看制動缸調節 | 有 | 約 4 秒 | 163_021-9 |
| ED250 Pendolino | `ed250` | 連續 | 制動手柄，連續 | | 約 18 秒 | ED250-001、ED250-018 |
| Dragon 2：E6ACTa、E6ACTadb、ET25 | `e6act` | 連續 | 制動閥，看制動管調節 | | 約 5 秒 | E6ACTa-014、E6ACTadb-027、ET25-002 |
| Traxx：E186、EU43、BR285 | `traxx` | 看馬達功率調節 | 制動閥，看制動管調節 | | 約 15 秒 | E186-133、E186-134、EU43-002、BR285-121 |
| Elf：EN76、EN96 | `elf` | 看馬達功率調節 | 主控制器，看電制和制動缸調節 | | 約 7 秒 | EN76-006、EN96-001 |
| EN57、EN71 | `en57` | 6 檔 | 電空制動，看制動缸調節 | | 約 4 秒 | EN57-009、EN71-004 |
| EU07、EP07、EP08 | `eu07` | 43 檔 | 制動閥，17 個位置 | | 約 45 秒 | EU07-001、EU07-096、EP07-135、EP08-001 |
| ET22 | `et22` | 48 檔 | 制動閥，連續 | | 約 45 秒 | ET22-1163 |
| Ty2 | `ty2` | 汽門，連續 | **不支援** | | 固定等 10 秒 | Ty2-70 |
| 其他 | `general` | | | | | |

- 括號裡的名稱共用同一份車型表：37WEa 是 EN98A 在遊戲列車清單上的型號；36WEa 和 36WEd 是同款車的不同版本，**沒有實測**，因為目前沒有這個編號的車可以載入。
- **BR285 回報的車型名稱是 `E186`**（遊戲的行為），所以 `VehicleDesignation` 分不出它和 E186；兩者用同一份車型表，控制方式相同。
- 每份車型表都至少用一台車，在單機的 Żmigród 測試環線上經由這個庫測過起步、制動、EB、解除和 EB 後再起步（2026-12-28）。細節見 [`docs/manual-test-checklist.md`](docs/manual-test-checklist.md)，每個值的來源寫在 JSON 的 `"$comment"` 裡。
- 「其他」是未知車型：只套用 `general.json`（速度、號誌、時間、列車參數等），其餘欄位回報 `null`，控制指令回傳 `Unsupported`，`IsProfileKnown = false`。Vectron 目前屬於這一類：遊戲有宣告它的 topic，但沒有列車可以測。
- `SetDoorsAsync` 目前所有車型都回傳 `Unsupported`。

### 已知限制

- **遊戲的 AI 駕駛開著時，所有控制都沒有作用，包括緊急制動**（實測 2026-12-28，多人伺服器 INT6，EN98A-004）：庫這時仍回傳 `Ok`，因為 MQTT 不會回報寫入有沒有被採用，請看 `TrainState.IsBotDriving`。關掉 AI 之後：
  - AI 駕駛中只要有任何用戶端寫入，遊戲就不再接受任何 MQTT 輸入，關掉 AI 也不會自己恢復，要等到有新的用戶端連上。庫發現這個狀態時，會另外開一條約 0.3 秒的連線（Client ID 是原本的加上 `-attach`，不訂閱也不發布），實測在關掉 AI 後 0.2～0.35 秒恢復。
  - AI 駕駛中閉迴路會暫停，庫不會自己寫入。只有緊急制動、`ReleaseAsync()` 和按鈕類指令（方向、門、EB 解除程序）會照樣立刻寫入。
  - AI 接手前的需求（牽引、制動、調速器目標）和進行中的緩解會清掉，不會在 AI 關掉後自己回來；控制權保留。
  - AI 駕駛中才設定的需求，以及還鎖定著的 EB（包括 `RecoveryFailed`），會在 AI 關掉後寫入。不要的話，先呼叫 `ReleaseAsync()`，EB 則呼叫 `EmergencyBrakeAsync(false)`。
- **Ty2 不支援常用制動**：遊戲沒有推送它的任何壓力，制動閥又只有「一直排風」和「保持」，無法調節，所以 `SetBrakeAsync` 回傳 `Unsupported`。牽引和 EB 可用；EB 解除用固定時間（10 秒，單機車頭實測），長編組要更久。
- **ED250、Impuls、Dragon 2 要由司機先啟動 ETCS**：在車上的 ETCS 螢幕完成司機代號、級別、列車資料、車次和啟動。沒有啟動的話，車動幾公尺就會觸發防溜制動，庫無法解除。
- **EU07、EP07、EP08、ET22 的牽引是檔位比例**：庫不會慢慢進檔，也不會避開電阻檔，由使用端控制。從靜止直接要求太多會讓馬達過載繼電器跳脫：ET22 單機車頭直接給 30%（第 14 檔）時，馬達電流衝到 800 A，之後沒有牽引力，要由司機復位（實測 2026-12-28）。起步請先給約 10%，車動了再慢慢增加。
- **讀不到停車制動的車型**：CD163、EN57、EN71、EU07、EP07、EP08、ET22、Ty2 的 `ParkingBrakeActive` 一律是 `null`，不會回傳 `ParkingBrakeApplied`。CD163 的停車制動按一下切換、沒有狀態 output，開著拉牽引只會拖著走、不會鎖。
- **Impuls 載入後要先把制動閥推到運轉位**（實測 2026-12-28，36wed-001）：可以直接行駛的 36wed 一開始制動閥（`physics_input_impuls/main_brake`）在制動位，制動管只有 4.2 bar。庫起步時不會動這支手柄，所以要求牽引後制動缸停在 2.2 bar、車不會動，EB 解除也會以 `RecoveryFailed` 結束。推到運轉位（1），等制動管回到 5 bar 再開始。在多人伺服器從 AI 接手的 EN98A 也可能這樣：AI 制動時會把這支手柄留在 3。
- **EN76、EN96 在 EB 解除後才連線的話，第一次起步可能沒有動力**（實測 2026-12-28，EN76-006）：遊戲只在數值改變時推送馬達功率，新的連線還讀不到它。這時庫只往牽引方向推 2 秒就停住，避免盲目加到滿；但車在 EB 之後約 7 秒才有動力。EB 前後保持同一個連線就沒有這個問題。
- **庫不操作停車制動**：所有車型都不會替使用端放開或拉上停車制動。
- **CD163 讀不到方向**：方向桿可以控制，但沒有 output，`TrainState.Direction` 一律未知。
- **Impuls 沒有電時只接受空檔**：主斷路器跳開後（例如按了車上的紅色按鈕），`SetDirectionAsync` 仍回傳 `Ok`，但前進和後退不會生效。請看 `TrainState.Direction` 確認。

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

### CI/CD

- **每個 PR，以及推送到 `dev`、`main`**（`build.yml`）：在 Windows 和 Linux 建置、測試、打包，再像使用者一樣安裝打包好的套件，確認 `srmqtt` 能啟動、函式庫能在新專案裡使用。
- **推 `v*` tag**（`release.yml`）：重跑上面全部檢查，通過後把同一份套件推送到 Forgejo registry，並建立附上套件的 GitHub Release。正式版（`v1.2.3`）的 commit 必須已經在 `main`；預先發行版（`v1.2.3-beta.1`）在 `dev` 或 `main` 都可以。

推送到 Forgejo 需要 repo 的 secret `FORGEJO_NUGET_TOKEN`（Forgejo 上有 `write:package` 權限的 token）。沒有設定時會顯示警告，套件只附在 GitHub Release。

給 AI 代理的專案規則在 [`AGENTS.md`](AGENTS.md)。

## 授權

[Apache License 2.0](LICENSE)。舊 mod（分支 `legacy-melonloader`）維持 GPLv3。
