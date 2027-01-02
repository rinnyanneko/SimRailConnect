# SimRailConnect.Mqtt 設計

日期：2026-12-11
狀態：草稿，待審

## 1. 目的與背景

SimRail 官方在 2026-11-19 的更新加入了 MQTT（測試版），在遊戲外提供列車資料，也能寫入駕駛輸入。原本的 SimRailConnect（SRC）是一個 MelonLoader mod，在遊戲行程內透過 IL2CPP 讀取 Pyscreen 資料。它有兩個根本問題：

- **會讓遊戲崩潰**：已知情境是單機出生在月台、等車進站，列車接近時遊戲崩潰。原因推測是號誌掃描讀到還沒載入完成的 AI 列車。崩潰發生在原生記憶體層，try/catch 攔不住。
- **遊戲更新就要重新對 IL2CPP 欄位和陣列位置**，維護成本高。

實測（Impuls、CD163）確認官方 MQTT 涵蓋了 SR-ATS 需要的大部分資料，且 session 開場時會推送完整的初始狀態。所以決定：SRC 停止開發，改做一個在遊戲外執行、連官方 MQTT 的 .NET 類別庫。

這個庫要把**各車型不同的 topic 和數值**統一成相同的欄位和指令，讓 SR-ATS 和之後的 .NET 專案共用同一份車型對照表，不必各自維護。

第一個使用者是 SR-ATS。目標是提供足夠的資料和控制，讓 SR-ATS 能實作 **ATO（自動速度控制）和 TASC（定點停車）**。

## 2. 目標、非目標、反目標

### 目標

- 連線 SimRail MQTT broker，自動重連，並正確處理 session 開始、結束和換車。
- 讀取：統一的速度、走行距離、號誌資訊、列車參數（`braking_factor`、`mass`、`length`）、遊戲時間、方向和門的狀態、保安裝置狀態。
- 控制：統一的牽引（0–1）、常用制動（0–1）、緊急制動、方向、開關門。
- TASC 支援（做法 B）：呼叫端給一個停車距離，庫用走行距離倒數剩餘距離。
- 車型對照表用 JSON 資料，新增車型時不用改 C# 程式碼。
- 提供命令列工具，連上遊戲即時顯示統一後的數值，供新增車型時實測。

### 非目標（v1 不做）

- 時刻表、車站、停車位置資料庫、列車座標。
- ATO 和 TASC 的控制演算法本身，例如速度曲線、停車曲線、何時加減速。這些由使用端（SR-ATS）實作。
- 取代 SRC 的 WebSocket 轉接程式。之後若要做，可以建立在這個庫上。
- 多人模式下讀取別人的列車。
- ETCS 欄位的統一。v1 只透過原始 topic 存取介面提供。
- 號誌以外的路線速限（MQTT 沒有提供）。

### 反目標（就算能動也算失敗）

- 在遊戲行程內執行任何程式碼。
- 在呼叫端沒有明確要求時，寫入任何控制 topic。
- 把未知或過期的值當成真實值回報，例如速度還不知道時回報 0。未知一律回報為「無值」，讓使用端可以進入故障狀態。
- 讓使用端為了支援某車型去寫車型判斷的程式碼。車型差異全部留在對照表裡。

## 3. 限制與已知事實（來自實測）

實測資料和探測腳本在 SRC repo 的 `tools/mqtt-probe/` 和 `mqtt-dumps/`（目前在 `claude/simrailconnect-mqtt-necessity-3cab5b` worktree，尚未 commit）。

**Broker**
- `127.0.0.1:1883`，MQTT 3.1.1，沒有驗證。
- 只在 session 中存在。玩家要先在 Options → Controls → External input 開啟，改設定後要重開 session。
- Client ID 會讓 broker 在重連時補送資料（遊戲重啟或回主選單則不會）。

**訊息格式**
- 收到的訊息：第一個 byte 是型別。`0x01` 後接 4 bytes little-endian float，`0x02` 後接字串。
- 寫入：直接送 4 bytes little-endian float，不加型別 byte。加了 `0x01` 前綴會被遊戲忽略（CD163 實測）。
- `request_topics`：送純文字 `all` 或某個前綴，回應在 `request_topics_response`，內容是 JSON `{Inputs:[{Topic,Type,CurrentValue}], Outputs:[...]}`。

**推送行為**
- Session 開場時，遊戲會在約 0.2 秒內推送所有 output 的初始值（CD163：84 個 topic）。之後只在數值改變時推送。
- `physics_output_*` 在 catalog 裡沒有 `CurrentValue`。中途才連上的話，要等它下次變化才知道值。
- `trainset/*` 和 `etcs/*` 在 catalog 裡有值。但 `etcs/*` 的 catalog 值不可靠：level 在 catalog 是 0，推送的卻是 4。
- Input topic 不會推送，只能查 catalog 讀取。
- 在車還沒載入完時查 catalog，結果會不完整。要等 `trainset/vehicle_designation`（或 `trainset/name`）出現後再查。
- **catalog 裡沒有 `trainset/vehicle_designation`**（寫計畫時查錄檔發現）：Impuls 和 CD163 行駛中的 catalog 有 `trainset/name`、`mass` 等 17 個 `trainset/*`，但就是沒有 `vehicle_designation`。它只在 session 開場時推送。所以中途才連上的話，只能從 catalog 裡出現哪些車型專屬的 topic 前綴來判斷車型，例如有 `physics_input_163/` 就是 CD163。
- 車還沒載入時，catalog 只有約 11 個 output、0 個 input（CD163 開場錄檔）。

**不分車型的 topic**
- `trainset/`：`vehicle_designation`（CD163 是 `"163"`）、`name`、`is_bot_driving`、`braking_factor`、`mass`、`length`、`doors`、`next_signal_distance`、`next_signal_speed`、`next_signal_next_speed`、`next_signal_shunting_speed`、`next_distant_signal_distance`、`next_crossing_signal_distance`。
- `physics_output_general/`：`time_hours`、`time_minutes`、`time_seconds`、`date_*`、`security_system_*_disabled`、`actual_cabin`、`speed_ctrl_status`。
- `physics_input_general/`：`drive_handle`、`main_brake`、`local_brake`、`direction_rq`、`emergency_brake_button`、`emergency_brake_button_flag`、`security_system_button`，還有其他欄位。

**特殊值**
- `3.4028235e38`（float 最大值）代表沒有目標，例如前方沒有號誌。
- `32767` 代表不限速。
- 號誌速度 `0` 代表停車。

**車型差異（目前已知）**

| | Impuls | CD163 |
|---|---|---|
| 速度 | `physics_output_impuls/velocity`，float，約 10 Hz | `physics_output_163/speedometer`，整數 0–119，約 0.6 Hz（只在整數改變時推送） |
| 走行距離 | `physics_output_impuls/odometer`，約 10 Hz | 沒有 |
| 牽引 | 有 `physics_input_impuls/drive_handle`，也有 general 的 | `physics_input_163/relative_power_switch` 等 |
| 制動 | `physics_input_impuls/main_brake` 和 general 的都存在，數值不同 | `physics_input_163/main_brake`，閒置時是 4 |
| 制動回饋 | `brakecyl_pressure`、`pipe_pressure` | `brakecyl_pressure`、`pipe_pressure`、`ed_pressure` |

**各車型手柄的控制方式**（來源：wiki `MQTT/Trains/*`，2026-12-11 查閱，尚未實測）

制動（`main_brake`）至少有三類：

| 類型 | 車型 | 數值意義 |
|---|---|---|
| 位置式，位置直接對應制動力，有連續區間 | EU07/EP07（4E）、EP08（102E）、ET22（201E）、Pendolino（ED250） | 4E/102E：0 停用、1 充風、2 運轉、3 初制動、4–6 全常用（3.4 bar）、7 再充、8 緊急。201E：3.5–5.5 是連續的制動區間。ED250：2.5–3.6 電制區間、4.5–5.5 制動區間、6 全制動、7 緊急 |
| 位置式，只有離散的位置 | Kibel（EN57/EN71） | 0 EP 緩解、1 EP 運轉、3 EP 制動、4 空氣運轉、5 保持、5.6 空氣制動、6 緊急、7 停用 |
| 自動復位式（遞減、保持、遞增） | Traxx（E186）、Traxx DE、Impuls（36WEd）、Dragon 2、CD163（71E）、Elf | Traxx/Impuls（36WEd）：1 運轉、2 遞減、3 保持、4 遞增、5 緊急。CD163：3 緩解、4 保持、5 制動、6 緊急。數值都不一樣 |

牽引也有多種：

| 類型 | 車型 | 數值意義 |
|---|---|---|
| 連續 | Pendolino（`drive_handle` 0–1）、Dragon 2（-1–1） | 線性 |
| 檔位 | EU07/EP08（`drive_handle` 0–43 整數）、CD163（`relative_power_switch` 1–12） | 離散檔位 |
| 自動復位式 | Traxx、Traxx DE（`drive_handle` 4 遞減、5 保持、6 遞增、7 最大） | 跟分段制動同一種操作 |

**牽引和制動共用一支手柄**的車型：
- Impuls（36WEd）：`drive_handle` 從 -1.001（制動）到 1（全牽引），0 是空檔。
- Elf：`drive_handle` 0 緊急、1 全制動、2 遞增制動、3–4 保持、5 遞增牽引。
- Traxx：`drive_handle` 0–2 是電制的遞增、保持、遞減，3 空檔，4–7 是牽引。

**電制**：有些車型的電制是另一支手柄，例如 CD163 的 `ed_brake`（0 遞增、1 保持、2 遞減）。有些在主制動手柄的區間裡，例如 ED250 `main_brake` 2.5–3.6。

**自動復位的按鈕和手柄**：wiki 寫「放開會回到某個位置」，但前面實測過，透過 MQTT 寫入的值不會自己回去，要由庫寫回原本的值。
- **單位還沒確認**：Impuls 的 `velocity` 最大值 28.24、`odometer` 從 0 到 85.6，兩者在 120 秒內的變化對不起來。可能是 m/s、km/h、公尺、公里或別的單位。

**環境**
- 使用端 SR-ATS 是 Godot 4.6 .NET，`net9.0`，授權 Apache 2.0。

## 4. 考慮過的做法

| 做法 | 取捨 | 結果 |
|---|---|---|
| 元件放在獨立的新 repo | 定位最乾淨，但要多維護一個 repo | 沒選 |
| **放在 SimRailConnect repo，舊 mod 移到獨立分支** | 沿用 repo 名稱、歷史和實測工具。`main` 改成新元件，舊程式碼保存在分支 | **選用**（使用者決定） |
| 放在 SR-ATS repo | 最快，但 Godot 會把資料夾內所有 `.cs` 編進遊戲組件，其他專案也不好引用 | 沒選 |

其他已確定的決策：

- **SR-ATS 直接用這個庫連 MQTT**，不經過外部轉接程式。這樣使用者只要開一個程式，ATS 的資料和控制路徑也最短。
- **TASC 的停車目標採做法 B**：呼叫端提供距離。拿號誌當目標時，呼叫端把 `next_signal_distance` 傳進來即可。座標和停車點資料庫不做。
- **ATO 和 TASC 的演算法放在使用端**，庫只負責讀得準、控得動。
- **授權**：新的 `main` 採 Apache 2.0（使用者確認沒問題），舊 mod 分支維持 GPLv3。

## 5. 設計

### 5.1 Repo 結構

- **舊 mod 保存**：把現在的 `main`（744f04e）打一個 tag `legacy-melonloader-final`，並建立 `legacy-melonloader` 分支。README 要說明舊版的位置和已知的崩潰問題。
- **切換方式**（設計者決定）：新的 `main` 接在原本的歷史後面，用一般的 commit 刪掉舊程式碼、加入新程式碼。不使用 orphan branch，這樣舊的 issue 和 PR 連結仍然有效。
- **發佈金鑰**：由 repo 擁有者在 Forgejo 產生一個有 `write:package` 權限的 token，存成 GitHub secret `FORGEJO_NUGET_TOKEN`。在 token 設定好之前，release workflow 只建置和打包，不推送。
- **新的 `main`**：

```text
SimRailConnect.sln
src/SimRailConnect.Mqtt/          類別庫，net8.0，NuGet 套件 SimRailConnect.Mqtt
src/SimRailConnect.Mqtt/Profiles/ 車型對照表 JSON（內嵌資源）
src/SimRailConnect.Mqtt.Cli/      即時檢視工具（dotnet tool 或單一 exe）
tests/SimRailConnect.Mqtt.Tests/  xUnit 測試
tools/mqtt-probe/                 從實測 worktree 搬過來的 Python 探測腳本
tests/fixtures/                   實測錄下的 .jsonl，供重播測試
LICENSE                           Apache 2.0
```

- **目標框架**：`net8.0`（LTS），SR-ATS 的 `net9.0` 可以直接引用。
- **唯一的外部相依套件**：MQTTnet。官方 wiki 的 C# 範例就是用它。
- **發佈**：推 tag 時由 GitHub Actions 建置、測試、打包，再推到自架 Forgejo（code.mirukuneko.cc，Forgejo 15）內建的 NuGet registry：`https://code.mirukuneko.cc/api/packages/mirukuneko/nuget/index.json`。這個網址不用登入就能讀取（2026-12-11 確認回應 200）。不使用 nuget.org。（2026-12-28 追加）正式版的 tag 必須在 `main`，預先發行版可以在 `dev`；發佈的是測試過的同一份套件，另外附在 GitHub Release。
- **SR-ATS 引用方式**：SR-ATS repo 加一個 `nuget.config`，新增上面這個來源，再用 `PackageReference` 引用。

### 5.2 對外 API（概念）

```csharp
var client = new SimRailMqttClient(new SimRailMqttOptions {
    Host = "127.0.0.1", Port = 1883, ClientId = "sr-ats"
});
client.StateChanged += (s, state) => { ... };   // 在背景執行緒觸發
client.ConnectionChanged += ...;
await client.StartAsync(ct);                     // 開始背景重連迴圈

TrainState state = client.Current;               // 不可變的快照，執行緒安全

await client.Controls.SetTractionAsync(0.4);
await client.Controls.SetBrakeAsync(0.6);
await client.Controls.EmergencyBrakeAsync(true);
await client.Controls.SetDirectionAsync(Direction.Forward);
await client.Controls.SetDoorsAsync(DoorSide.Right, open: true);

client.StopTarget.Arm(distanceMeters: 350);      // TASC 做法 B
double? remaining = client.Current.StopTarget?.RemainingMeters;
client.StopTarget.Cancel();

float? raw = client.Raw.Get("physics_output_163/ed_pressure");  // 逃生門：直接讀原始 topic
```

**`TrainState` 欄位**：全部可為 null，null 代表未知。
- **連線與車輛**：`Connection`（Disconnected / Connecting / Connected / Ready）、`VehicleDesignation`、`ProfileId`、`IsProfileKnown`、`IsBotDriving`。
- **運動**：`SpeedKmh`、`SpeedSource`（例如 `velocity` / `speedometer`）、`SpeedResolution`、`DistanceMeters`（累計走行距離）、`DistanceSource`（Odometer / IntegratedSpeed）。
- **號誌**：`NextSignal`（`DistanceMeters`、`SpeedKmh`、`NextSpeedKmh`、`ShuntingSpeedKmh`、`IsStop`、`IsUnlimited`）、`NextDistantSignalDistanceMeters`。已經把特殊值轉好：沒有目標是 null，不限速是 `IsUnlimited`。
- **列車參數**：`BrakingFactor`、`MassKg`、`LengthMeters`。
- **其他**：`GameTime`、`Direction`、`Doors`、`BrakeCylinderBar`、`BrakePipeBar`、`SecuritySystems`（SHP、CA 等停用狀態和燈號）。
- **時間戳**：每個欄位都附「最後更新時間」，讓使用端判斷資料是否過期。

**`Raw`**：任何 topic 的最新值和更新時間。這是給對照表還沒涵蓋的需求用的。

**數值的意義**（設計者決定）：遊戲只在值改變時推送，所以收到的值在斷線或換車之前都視為有效。欄位的時間戳是「最後一次收到的時間」，不代表資料過期，使用端不能拿它來判斷過期。

**`Ready` 的定義**（設計者決定）：同時滿足以下三點才算 `Ready`：
- 已連線。
- 已選定車型表（依 `vehicle_designation` 或 catalog 的 topic 前綴，見 5.4），或確定是未知車型。
- 已拿到一份有 input 的 catalog 回應。

`Ready` 不保證每個欄位都有值。

**中途才連上的限制**（設計者決定，接受這個限制）：如果在 session 進行中才連上，而且車是停著的，像 CD163 `speedometer` 這種只在變化時推送的欄位，會一直是 null，直到車開始動。使用端（SR-ATS）在速度未知時要維持故障狀態。正常用法是 SR-ATS 先啟動、持續重連，這樣在 session 開場時就已經連上，會收到完整的初始推送。（2026-12-28 更新：所有車型的速度改用 `trainset/speed`，catalog 有目前值，所以速度不再受這個限制；制動缸、制動管等車上的 output 仍然受限。）

**控制權**（設計者決定）：
- 控制 API 要先呼叫 `Controls.Engage()` 才能用。沒有 Engage 時呼叫控制 API，會回傳 `NotEngaged`，不會寫入。
- `Controls.Release()` 釋放控制權：
  - 牽引寫成 0。
  - 制動維持在目前的力道，不會因為釋放控制而突然鬆開制動：`stepped` 寫成保持，`range` 和 `positions` 不改動目前的位置。
  - 停止閉迴路，之後不再寫入。
- 斷線、換車、`Dispose` 時一律等同 `Release()`。
- `EmergencyBrakeAsync(true)` 不需要 Engage 也能呼叫。這是保安裝置的需求，例如 ATS 介入時，ATO 不一定處於 Engage 狀態。
- 玩家手動操作和 MQTT 寫入同時發生時，遊戲怎麼處理還不知道，列在第 7 節要實測。

### 5.3 車型對照表（JSON）

分兩層：`general.json` 定義不分車型的 topic；每個車型一個檔，例如 `impuls.json`、`163.json`，用 `trainset/vehicle_designation` 的值選擇，只寫跟 general 不同的部分。

**讀取欄位**：topic、單位換算（倍率和位移）、解析度描述。

**控制：統一的指令，加上每支手柄的「驅動方式」**

使用端只看到統一的指令：
- `SetTraction(0–1)`
- `SetBrake(0–1)`
- `EmergencyBrake`
- 方向、門

車型表把每個統一指令對應到一支或多支手柄。每支手柄宣告自己的驅動方式，庫依驅動方式決定怎麼寫入。v1 支援四種驅動方式：

1. **`range`（位置式，連續）**：一段或多段 `[輸入起點, 輸入終點] → [寫入起點, 寫入終點]` 的線性對應。
   - 例如 ET22 制動：0 → 2（運轉）、0.01–1 → 3.5–5.5。
   - 例如 Pendolino 牽引：0–1 → 0–1。
   - 多段的寫法能處理中間不連續的情況。
2. **`positions`（位置式，離散）**：一個「位置值 → 對應的 0–1 強度」清單，庫選最接近需求、且不低於需求的位置。
   - 例如 EU07 牽引的 0–43 檔、CD163 的 `relative_power_switch` 1–12、Kibel 制動。
   - 「不低於需求」是設計者的決定：制動寧可多一點也不要不足。牽引則選最接近的檔位，由設定決定。
3. **`stepped`（自動復位式）**：宣告「遞減、保持、遞增」三個值和一組回饋 topic。庫內建閉迴路：把 0–1 換算成目標回饋值，依實際回饋寫入遞增、保持、遞減，到達目標後寫入保持。強度 ≥ 1 時一律寫遞增，不做回饋調節。
   - 例如 Traxx、Impuls（36WEd）、Dragon 2、CD163、Elf 的制動，以及 Traxx 的牽引。
   - 回饋可以是單一 topic（預設 `brakecyl_pressure`），也可以是加權組合。例如 CD163 要把 `ed_pressure` 算進去，不然電制生效時制動缸壓力低，迴路會一直加壓造成過度制動。牽引的回饋可以用牽引力或馬達電流這類 topic。
4. **`momentary`（按鈕）**：按下值、放開值、按住時間。庫負責按下後寫回放開值。
   - 用在緊急制動按鈕、方向按鈕這類。

**共用手柄**：一支手柄可以同時被牽引和制動使用，例如 Impuls（36WEd） 的 `drive_handle`、Elf 的 `drive_handle`。車型表要宣告共用，庫就會把牽引和制動的需求合成一個值寫入：
- 有制動需求時，制動優先，牽引視為 0。這是設計者的決定，符合保安原則。
- 例如 Impuls（36WEd） 的 `drive_handle` 用 `range`：制動 0–1 → 0 到 -1.001，牽引 0–1 → 0 到 1。

**多支手柄組成一個指令**（設計者決定）：一個統一指令可以依序對應多支手柄。
- 例如 Pendolino 的制動：先用 `main_brake` 的電制區間，需求再大才進入空氣制動區間。
- 例如 CD163：`SetBrake` 可以同時驅動 `ed_brake` 和 `main_brake`。
- 每支手柄負責 0–1 的哪一段由車型表定義。v1 先支援「依序分段」這一種組合方式。

**0–1 的意義**（設計者決定）：代表「指令的強度」，以全常用制動或最大牽引為 1，不保證跟減速度或牽引力成正比。ATO 和 TASC 需要的減速度控制，由使用端用實測的速度變化另外閉一層迴路。這樣庫不用知道列車動力學，也符合「演算法放在使用端」的原則。

**緊急制動**（使用者決定）：一律把制動手柄放到 EB 位置，不使用緊急制動按鈕。
- 每種車型在車型表裡指定「哪支手柄的哪個值是 EB」。依 wiki，大部分是 `main_brake`（2026-12-28 實測後，Impuls 用 `drive_handle` -1.001，其餘和下面相同，以車型表為準）：
  - EU07/EP08/ET22：8
  - CD163、Kibel：6
  - Pendolino：7
  - Traxx、Traxx DE、Impuls（36WEd）：5
  - Dragon 2：4
- **例外：Elf**。它的 `main_brake` 其實是單獨制動，EB 在 `drive_handle` 的 0。
- **EB 同時切斷牽引**（設計者決定）：EB 啟動時，除了 EB 手柄之外，每支有牽引功能的手柄都寫回它的空檔或運轉位置（`RunningValue`），共用手柄也一樣。EB 手柄本身不另外寫入，以免把 EB 蓋掉，例如 Elf 的 EB 就在 `drive_handle`。
- **EB 鎖定**：EB 啟動後，庫鎖住那支手柄，牽引和常用制動的寫入（包括閉迴路）一律不寫，避免把 EB 蓋掉。只有呼叫 `EmergencyBrakeAsync(false)` 才解除。
- **行進中也要能解除**（使用者需求）：有些保安裝置在速度降到目標速度後就解除 EB，讓列車繼續行駛。所以解除不能限定在停車後，解除後制動也必須真的緩解。
- **EB 解除程序**（使用者指出：大多數車型在 EB 後，要按充風按鈕才能重新充風）：每種車型的車型表定義一段「EB 解除程序」，由幾個步驟組成。呼叫 `EmergencyBrakeAsync(false)` 時，庫依序執行。可用的步驟有：
  - 把手柄寫到某個值，例如運轉位置，或短暫使用充風或高流量充氣位置。
  - 按一下 `momentary` 按鈕，按住固定時間後放開。
  - **按住直到條件成立**：按下按鈕後一直按住，直到某個 topic 符合條件才放開，並設定逾時時間。逾時時也要放開按鈕。
    - 例如 Impuls（36WEd）（使用者提供）：按住 `unlock_brake_pipe`，直到 `brakepipelocked` 指示燈熄滅（= 0）才放開。
  - 等待一段時間。
  - 等到某個 topic 符合條件，例如 `pipe_pressure` ≥ 4.8 bar，並設定逾時時間。
  - 條件可以是「等於、大於等於、小於等於某個值」。如果條件 topic 只在變化時推送，連上後從沒收到過值的話，視為條件不成立，靠逾時結束。
- **候選的充風 topic**（依 wiki，要實測哪個才對）：
  - Impuls（36WEd）、Elf、Pendolino：`unlock_brake_pipe`
  - Impuls（36WEd） 另外有 `brakepipelocked` 指示燈
  - Traxx、Dragon 2、EU07：`brake_releaser`
  - CD163：`release_brakes`
  - 很多車的 `main_brake` 有「充風」或「高流量充氣」位置
- **EB 狀態**：`TrainState` 加上 `EmergencyBrake` 狀態，值有 `Off`、`Active`、`Recovering`、`RecoveryFailed`。程序逾時就停在 `RecoveryFailed`，手柄維持 EB，由使用端決定要不要重試。
- 車型表沒有定義 EB 解除程序的話，解除時只把手柄寫回運轉位置，並在狀態裡標出「沒有解除程序」。
- 前面說「充風或高流量充氣這類特殊位置不由庫自動使用」，只有 EB 解除程序是例外。
- **解除後的需求**（2026-12-12 實機驗收後使用者決定，取代原本的「交還給最新的需求」；在 EB 解除程序完成後才做）：
  - 解除完成（`Recovering → Off`，以及從 `Off` 或沒有解除程序的解除）時，**所有需求歸零**：牽引 0、制動 0（調速器本來就會清掉目標和滑行）。`Engage` 狀態維持不變。
  - EB 期間（`Active`、`Recovering`、`RecoveryFailed`）呼叫的 `SetTraction` / `SetBrake` 回傳 `EmergencyActive`，需求不會被記下。使用端要在 `Emergency` 回到 `Off` 之後再設定需求。
  - 如果控制處於 `Engage` 狀態，閉迴路從目前的回饋值以制動 0、牽引 0 繼續控制（`stepped` 制動寫遞減，讓制動真的緩解）。
  - 如果沒有 `Engage`，`range` 和 `positions` 寫到運轉位置；`stepped` 寫遞減，直到回饋接近 0（或緩解停滯），再寫保持。
  - 原因（驗收）：CD163 在 `SetBrake(1)` 時 EB，解除後交回的全制動需求讓制動缸在 6.45–6.79 bar 之間來回調整，停不下來。
- 庫不負責判斷什麼時候可以解除，由保安裝置自己決定。
- 空氣制動在 EB 後要重新充風，解除後制動力不會馬上消失。使用端的速度控制要把這段延遲考慮進去。
- 共用手柄（例如 Elf、Impuls（36WEd） 的 `drive_handle`）在 EB 期間，牽引需求一樣不寫入。

**緩解**：`SetBrake(0)` 寫到運轉位置（`range` 和 `positions`），或在 `stepped` 時遞減到回饋接近 0 再寫保持。充風或高流量充氣這類特殊位置不由庫自動使用。
- **按鈕型輸入**：遊戲不會自動彈回，所以要定義「按下值、放開值、按住時間」，庫負責按下再放開。
- **未對照到的指令**：呼叫時拋出 `NotSupportedException`，或回傳 `Unsupported` 結果。不能默默不做。

v1 原本只收錄 **Impuls** 和 **CD163** 兩種實測過的車型。2026-12-28 追加（使用者要求加入所有遊戲內車輛）：ED250、Dragon 2、Traxx、Elf、EN57/EN71、EU07/EP08、ET22、Ty2，都在單機實測過；同一份車型表裡沒有實測的型號見 README。遇到未知車型時只套用 general，取不到的欄位回報 null，`IsProfileKnown = false`。

**v1 的最低要求**（設計者決定）：每種車型至少要有速度、牽引、常用制動、緊急制動。例外是 Ty2（2026-12-28）：遊戲沒有推送任何壓力，制動閥也只有「一直排風」和「保持」，定時排風的結果又隨車列長度改變，所以不提供常用制動，`SetBrake` 回傳 `Unsupported`。ATO 和 TASC 不需要門和方向，所以這兩項如果還沒實測出 topic，v1 可以回報 `Unsupported`。

### 5.4 連線生命週期

1. 背景迴圈每秒嘗試連線。broker 只在 session 中存在，所以連不上是常態，不算錯誤。
2. 連上後訂閱 `#`。也可以改成只訂閱需要的前綴，由實作決定。開場推送會一次送來全部初始值。
3. 連上後立刻查一次 `request_topics` `all`。如果 catalog 裡沒有任何 input（車還沒載入），每 2 秒重查，直到有 input 為止。
4. 選擇車型表：收到 `trainset/vehicle_designation` 就依它選擇；還沒收到時，依 catalog 裡出現的車型專屬 topic 前綴選擇（車型表裡宣告 `topicPrefixes`）。開場時收到 `vehicle_designation` 後，再查一次 catalog，補上 `trainset/*` 和 input 的目前值。
5. `vehicle_designation` 或 `name` 改變（換車），或斷線重連時：清除車型相關的狀態（包括 `physics_*` 和 `trainset/*` 的值），重新執行第 3、4 步。
6. 斷線時，所有欄位標為未知（不能保留舊值），`Connection = Disconnected`。
7. （2026-12-28 追加）單機重新開始任務時，連線不會中斷，同一車型也不會再推送 `vehicle_designation`，唯一的跡象是 catalog 的 input 消失。所以 `Ready` 時每 5 秒查一次 catalog（`CatalogPollInterval`，唯讀），input 消失就當成換車：清除狀態並釋放控制。
8. （2026-12-28 追加）`vehicle_designation` 有時帶車號（`EN76-022`、`EP08-001`），先比對完整的值，再比對車型加分隔符號；都對不上才看前綴。
9. （2026-12-28 追加，使用者要求修正）遊戲的 AI 駕駛開著時不理會 MQTT 寫入；只要有用戶端在這時寫入，catalog 裡所有 input 的 `CurrentValue` 就變成空字串，遊戲不再接受任何輸入，關掉 AI 也不恢復，直到有新的用戶端連上（實測 INT6，`rec-20261228-214853`、`rec-20261228-224040`）。處理方式：
   - `trainset/is_bot_driving` 從 1 變 0 時立刻查 catalog。input 全部是空的，就用另一個 Client ID（加上 `-attach`）開一條 300 ms 的連線，不訂閱也不發布，然後再查一次；沒有恢復就每 2 秒（`CatalogRetryInterval`）重試。AI 駕駛中或 AI 狀態未知時不開。
   - AI 移動過手柄，所以 AI 關掉時和 input 恢復時，都忘掉庫自己寫過的值，起步程序和緩解追蹤重新開始，目前的需求和鎖定的 EB（包括 `RecoveryFailed`）再寫一次。
   - AI 接手時清掉之前的需求（牽引、制動、調速器目標）和進行中的緩解，不寫入任何東西，控制權保留：舊的牽引不能在 AI 關掉後自己回來，AI 加上的制動也不能被先前的緩解放掉。
   - （2027-01-02 code review 後追加）AI 駕駛中閉迴路不計算也不寫入；按住的調速器設定鍵在 AI 關掉後才放開。重寫 EB 不改變 EB 狀態，`RecoveryFailed` 會保留。

Input 的目前值只能靠查 catalog 取得。v1 只在第 3、4、7、9 步查，加上庫自己寫入後記住的值。

`Ready` 的定義相應調整為：已連線、已選定車型表（依 designation 或 topic 前綴，或確定是未知車型），而且已拿到一份有 input 的 catalog。

### 5.5 TASC 支援（停車目標）

- `Arm(d)`：記下當時的累計走行距離 `D0`，之後的剩餘距離是 `d - (Distance - D0)`。
- **走行距離的來源**：車型表有 odometer 就用它；沒有的話，對速度做時間積分。`DistanceSource` 會標明來源，讓使用端知道精度。
- 斷線、換車或 `Cancel()` 時清除目標。
- CD163 沒有 odometer，速度又只有整數、約 0.6 Hz，用積分算出的距離精度很差，見第 7 節。

### 5.6 執行緒

- MQTTnet 在背景執行緒收訊息。庫在內部更新後，用原子替換的方式發佈新的不可變 `TrainState`。
- 事件在背景執行緒觸發，依快照的先後一個一個觸發（2027-01-02）。Godot 這類使用端要自己切回主執行緒（例如用 `CallDeferred`），或在 `_Process` 裡輪詢 `client.Current`。
- 制動閉迴路在庫內部的計時器上執行，週期由實作決定，約 10 Hz。

### 5.7 安全行為

- 只有呼叫端明確呼叫控制 API 時才寫入。
- `EmergencyBrakeAsync(true)` 直接寫入，不經過閉迴路。
- 斷線或換車時停止制動閉迴路，不再寫入。
- 遊戲的 AI 駕駛開著時寫入沒有作用，但仍回傳 `Ok`；AI 關掉後的處理見 5.4 第 9 點。
- `Dispose` 時停止所有迴圈。庫不會替使用端把制動放掉。

### 5.8 命令列工具

`SimRailConnect.Mqtt.Cli` 連上遊戲後，即時顯示：
- `TrainState` 的所有欄位和來源
- 目前選到的車型表
- 有推送但車型表沒對照到的 topic

新增車型時，先用這個工具和 `tools/mqtt-probe` 確認 topic 和單位，再寫 JSON。

### 5.9 測試

- **單元測試**：訊息解碼、特殊值、單位換算、檔位對應、分段制動閉迴路（用假的回饋）、停車目標倒數。
- **重播測試**：用 `tests/fixtures/` 裡的實測 `.jsonl` 餵給一個內建的假 broker 或假傳輸層，驗證 Impuls 和 CD163 的 `TrainState` 結果。
  - **現有錄檔**（都在 `mqtt-dumps/`）：
    - Impuls 行駛：`233011`，有 114 次 catalog 回應。
    - CD163 行駛：`233605`，有 115 次 catalog 回應。
    - CD163 session 開場：`202353`，有開場推送、`vehicle_designation` 和 1 次 catalog 回應。
    - CD163 比對錄檔：`195333`，沒有 catalog。
  - **還缺的錄檔**：換車、斷線重連、Impuls 的 session 開場。實作開始時要先補錄這三種。
- **實機驗證**：寫一份手動測試清單，用 CLI 在遊戲裡確認，至少涵蓋 Impuls 和 CD163 的讀取、牽引、制動。

### 5.10 車上調速器（2026-12-12 追加，使用者決定放進 v1）

有些車（目前是 CD163）有車上的自動調速器：司機設定目標速度，車子自己控制牽引和電制。CD163 的 ATO 用調速器，不用手動模式的 `main_controller`。

**實測事實（2026-12-12，錄檔 `simrail-mqtt-20261212-165017`、`170056`、`171046`，寫入測試 `170038`、`170302`）：**
- `physics_input_163/control_mode`：1 自動、0 手動，可以寫入。開啟時 `physics_output_general/speed_ctrl_status` = 1。
- 設定速度：小鍵盤按下時 `physics_input_163/speed_ctrl_rq` 短暫變成該鍵的速度，放開回 0。寫入 `speed_ctrl_rq` = 60、1 秒後寫回 0，車上的設定速度會變成 60。可用的值是 0–120 之間 10 的倍數（使用者提供）。**目前的設定速度讀不到。**
- `physics_input_163/driving_mode`：0 停車、1 滑行、2 運轉、3 啟動，可以寫入。使用者提供的操作方式：起步放「啟動」直到速度 ≥ 5 km/h，之後放「運轉」；低於設定速度要滑行時放「滑行」；停車時放「停車」。
- 「停車」位：車停著時會施加約 1.9 bar 的保持制動，切到「啟動」後自動緩解；行進中切到「停車」只會切斷牽引，不會制動。
- 「滑行」位：超過設定速度時調速器還是會用電制減速。
- 自動模式下 `main_brake` 放到制動位，調速器會立刻切斷牽引（`traction_force_actual` 變 0），電制一起作用。
- **自動模式下停車後會自動卸壓**：車停下、撥桿在「停車」時，把 `main_brake` 從制動位（或 EB）退回「保持」，制動缸壓力會自己降到約 1.9 bar 的保持制動，不用放到「緩解」（錄檔 `171046`：常用制動 34.9–45 秒、EB 84.8–100 秒；使用者說明是自己退回保持位）。行進中的「保持」仍然保持壓力。手動模式下保持位不會自己卸壓（錄檔 `165017`）。

**API：**
```csharp
await client.Controls.SetSpeedTargetAsync(80);   // 目標速度 km/h
await client.Controls.CoastAsync();              // 滑行
bool hasRegulator = client.Controls.HasSpeedRegulator;
```
- 需要 Engage，跟其他控制 API 一樣。
- 車型表沒有調速器時回傳 `Unsupported`。
- 有調速器的車型，`SetTractionAsync` 回傳 `Unsupported`（v1 不支援 CD163 的手動牽引）。`SetBrakeAsync` 和 EB 照舊。
- 使用端用 `HasSpeedRegulator` 決定要給目標速度還是牽引力道。這是能力判斷，不是車型判斷。
- 快照：`TrainState.SpeedRegulator`（`SpeedRegulatorState(double? TargetKmh, bool IsCoasting, Reading<bool>? Active)`），目前車型表沒有調速器時是 null。`Active` 來自讀值 `speedRegulatorActive`（非 0 = true），未知是 null。

**行為（設計者決定）：**
- **目標速度往下取整**到車型表的設定值（例如 75 → 70，5 → 0），寧可慢也不要超過要求。車型表驗證要求第一個設定值等於 `releaseValue`，所以不會往上取整；目標等於 `releaseValue` 時撥桿放停車、不按設定鍵。
- 有目標或要求滑行時，控制迴圈寫入 `control_mode` = 1（跟上次寫的相同就不重寫，實際上每次接管只寫一次）。
- **設定速度**：取整後的值跟上次按的不同時，按一次鍵（寫入值，`PressMs` 後寫回 0）。因為讀不到目前的設定值，另外每隔 `RepressInterval` 重按一次，蓋掉玩家手動的修改。
- **撥桿由庫自動決定**，跟上次寫的不同時才寫：
  - EB 啟動中或已 Release → 停車
  - **制動中 → 停車**（R15，2026-12-12 CD163 驗收後改，原本是滑行）：制動需求 > 0，或某支 `stepped` 制動手柄還在緩解（控制迴圈最後算出的值是 `decrease`，而且沒有因緩解停滯而結束；包括 EB 解除後的自動緩解）。原因：自動模式下，制動還在緩解時設定目標速度，遊戲會鎖住牽引，直到撥桿回到停車再推上去才解除。制動中放停車，等於每次制動都經過一次停車，萬一還是鎖住，下一次制動就會解開。緩解結束（回饋到達目標或緩解停滯）後才照下面的規則走。設定鍵照常按（按鍵不會動撥桿）。
  - 呼叫了 `CoastAsync()` → 滑行（制動中一樣先放停車，制動結束後才滑行）
  - 目標 = `releaseValue`（CD163 是 0）→ 停車
  - 目標 > 0，速度未知或 < `StartUntilKmh`（5）→ 啟動
  - 目標 > 0，速度 ≥ 5 → 運轉
  - **2026-12-28 實測後的修正：** 撥桿放過停車之後（制動、EB、Release、停車目標），不管速度多少都要先在啟動停留 `startMs`（CD163：6 秒）才改運轉。行進中制動後直接從停車到運轉，25 秒都沒有電流；放啟動約 3 秒就有。從滑行回運轉不需要。
- **EB**：除了原本的 EB 寫入，撥桿也寫成停車，並清掉目標和滑行。EB 解除後撥桿留在停車，等使用端下一次呼叫 `SetSpeedTargetAsync` 或 `CoastAsync` 才會動。
- **Release**：撥桿寫成停車（停著時有保持制動，行進中只切斷牽引）；`control_mode` 和設定速度不動。
- 斷線、換車時跟其他控制一樣停止，不再寫入。

**車型表：** 新增選填的 `speedRegulator` 區塊：
```json
"speedRegulator": {
  "enable": { "topic": "physics_input_163/control_mode", "on": 1 },
  "setpoint": { "topic": "physics_input_163/speed_ctrl_rq", "values": [0,10,20,30,40,50,60,70,80,90,100,110,120], "releaseValue": 0, "pressMs": 1000, "repressIntervalMs": 5000 },
  "mode": { "topic": "physics_input_163/driving_mode", "stop": 0, "coast": 1, "run": 2, "start": 3, "startUntilKmh": 5, "startMs": 6000 }
}
```

### 5.11 停車制動與牽引連鎖（2026-12-12 追加，使用者決定）

使用者確認：Impuls 36WEd（ED250 也一樣）在停車制動開著、或制動沒有完全緩解時給牽引，會鎖住牽引，主控制器回 0 才解開。CD163 的停車制動按一下切換、沒有狀態 output，開著拉牽引只會拖著走、不會鎖，所以 CD163 不加任何東西。

- 新讀值 `parkingBrakeActive`（Impuls：`physics_output_impuls/spring_brake_active`），對應 `TrainState.ParkingBrakeActive`，未知是 `null`。
- 有對照而且讀到開著時，`SetTractionAsync` 和 `SetSpeedTargetAsync` 回傳新的 `ControlResult.ParkingBrakeApplied`，不記需求、不寫入；未知不擋。降低動力的指令一律不擋：牽引 0、取整成停車的目標、`CoastAsync`。牽引中才拉上停車制動不自動寫入（控制只在明確呼叫時寫）。
- 使用者補充（2026-12-12）：Impuls 的制動只有主控制器在牽引 0%（0.001）時才緩解，空檔 0 保持制動；制動缸還有壓力時放 0.001 會鎖牽引，回空檔 0 解開。司機的操作：放 0.001 等制動缸歸零 → 回 0 → 推到要的牽引。
- 車型表選填 `commands.tractionInterlock { feedback, releasedAtOrBelow, releaseValue, unlockValue, unlockMs = 500 }` 是起步程序：已 Engage、牽引需求 > 0、沒有制動需求時，feedback 已知而且高於門檻寫 `releaseValue`（緩解中）；降到門檻以下寫 `unlockValue` 並保持 `unlockMs`（解鎖，用注入的 TimeProvider 計時）；然後寫需求。需求變 0、制動需求、Release、EB 讓程序回到起點；feedback 又升到門檻以上從緩解重來。要求牽引時已經在門檻以下：只有知道牽引手柄不在 `releaseValue`（store 裡最後一次推送或寫入的值）才直接寫需求，否則先解鎖。Engage 和 EB 解除也讓程序回到起點；程序中 feedback 變成未知或 NaN 當作已緩解（先解鎖）。程序開始時未知（或 NaN）的 feedback 不擋，直接寫需求（制動缸第一次推送前仍有被鎖的風險）。牽引需求 0 照舊寫運轉位置。制動需求永遠優先；EB 期間不寫任何東西；EB 路徑不變。程序中的牽引仍回傳 `Ok`。驗證：牽引只能有一支手柄、不能有 speedRegulator、牽引段不能是 stepped；`releaseValue`、`unlockValue` 有限值；`unlockMs` > 0。Impuls：制動缸、0.1 bar、0.001、0、500 ms（門檻和時間是保守值，未實測；190202 錄檔顯示主控制器在 0 時制動缸降得慢，0.001 後降得快）。
- 庫不操作停車制動。
- **2026-12-28 實測後的修正：**
  - Impuls 的 500 ms 解鎖步驟是必要的：空氣制動還有殘壓時（例如 EB 解除後）離開空檔會鎖住牽引，制動缸歸零也沒用，要回 0 才解開。但停車時回 0 會在半秒內重新施加 2.3 bar 的保持制動，照上面的規則會從頭重來，車永遠不動。所以追加選填的 `reapplyGraceMs`（Impuls 5000）：從解鎖開始算，這段時間內 `feedback` 高於門檻不重來。保持制動本身不會鎖牽引，給牽引後約 2 秒緩解。
  - `unlockMs` 可以是 0（跳過解鎖）。牽引段可以是 `stepped`，但必須有 `released`。
  - 同一個程序也用在 EU07 和 ET22：接觸器只在第 1 檔閉合，所以 `unlockValue` 是 1。
  - 開始時 `feedback` 未知，但已知手柄停在 `releaseValue` 的話，先解鎖再寫需求。
  - Traxx（BR285、EU43、E186）和 Dragon 2 高速時只用電制，制動缸一直是空的，但電制還沒結束就給牽引一樣會鎖住。所以追加選填的 `brakingWhile`（條件：馬達功率是負的）和 `brakingReleaseMs`（條件最後一次成立之後再等的時間）：等待期間和制動缸還有壓力時一樣，手柄停在 `releaseValue`。Traxx 功率歸零後車輛還會保持制動約 8 秒，而且沒有任何 topic 看得到，所以是固定等 10 秒；Dragon 2 功率歸零後就解開，等 1 秒。
  - 偵測牽引鎖定和處理由使用端負責，庫只做預防的程序（使用者 2026-12-12 決定）。

## 6. 留給實作者決定的部分

- 類別、命名空間、檔案的細部命名。
- 訂閱 `#` 還是只訂閱必要的前綴。
- 制動閉迴路的週期、遲滯和參數。
- JSON schema 的確切格式（需要附 schema 檔和驗證）。
- CLI 的畫面呈現方式。
- 速度積分的方法，例如梯形積分。

## 7. 待確認的問題（實作前要實測）

> 2026-12-28：全部有答案，見 `docs/manual-test-checklist.md`。只剩 Impuls 的門：按鈕和燈號量到了，但沒有確認門真的打開，所以不收錄。

1. **單位**：Impuls 的 `velocity` 和 `odometer` 的單位。CD163 的 `speedometer` 應該是 km/h。
2. **制動 topic**：Impuls 的 general `main_brake` 和車型專屬的 `physics_input_impuls/main_brake`，哪一個真的控制制動？兩者的數值意義是什麼？
3. **牽引**：Impuls 和 CD163 的牽引要寫哪個 topic、什麼數值範圍。
4. **緊急制動**：`emergency_brake_button_flag`、`emergency_brake_button`、`main_brake` 的緊急段，哪一個在這兩種車型上有效？
5. **手動操作和 MQTT 寫入的衝突**：庫寫入 `main_brake` 或牽引之後，玩家再用鍵盤或搖桿操作，遊戲會怎麼處理？是後寫的覆蓋，還是忽略手動輸入？這會影響 SR-ATS 要怎麼從 vJoy 和 SRC 的寫入方式轉換過來。
6. **門和方向的 topic**：Impuls 有 `door_left`、`door_right`、`door_close`、`direction_rq`，CD163 有 `direction_controller`。要實測寫入值的意義。
7. **電制的回饋**：CD163 的 `ed_pressure` 跟 `brakecyl_pressure` 要怎麼組合成制動回饋。
8. **EB 解除程序**：每種車型 EB 後要用哪個充風按鈕或手柄位置、按的順序、要按多久、能不能在行進中做，以及從開始解除到制動缸壓力降下來要多久。實測結果直接寫成各車型的 EB 解除程序。
9. **CD163 的 TASC 精度**：沒有 odometer、速度又粗，靠積分夠不夠 TASC 用？如果不夠，是否接受「CD163 不支援 TASC」，或者用 `next_signal_distance` 的變化量來校正？
