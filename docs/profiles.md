# 車型對照表（vehicle profile）

SimRail 各車型的 MQTT topic 和數值意義都不同。SimRailConnect.Mqtt 把這些差異全部放在 JSON 車型表裡：使用端只呼叫統一的 `SetTractionAsync` / `SetBrakeAsync` / `EmergencyBrakeAsync`，不需要寫任何車型判斷的程式碼。新增車型只要加一個 JSON 檔，不用改 C#。

JSON 格式的正式定義在 [`src/SimRailConnect.Mqtt/Profiles/profile.schema.json`](../src/SimRailConnect.Mqtt/Profiles/profile.schema.json)。內建的車型表以內嵌資源的方式放在 `src/SimRailConnect.Mqtt/Profiles/Data/`，都是在遊戲裡實測寫成的，可以當成新增車型的範本：

| 檔案 | 車型 | 適合當什麼的範本 |
| --- | --- | --- |
| `general.json` | 所有車型共用的 topic | |
| `impuls.json` | Impuls 36WEd、EN98A（36WEa、37WEa 沒有車可以測） | 牽引和制動共用一支連續手柄、起步程序、方向按鈕 |
| `163.json` | CD163 | 車上調速器、`stepped` 制動閥、方向桿 |
| `ed250.json` | ED250 Pendolino | 有禁用區間的 `range` 制動 |
| `e6act.json` | Dragon 2（E6ACTa、E6ACTadb、ET25） | 用制動管壓力調節的 `stepped` 制動 |
| `traxx.json` | Traxx（E186、EU43、BR285） | 牽引和制動都是 `stepped`，有獨立的空檔位置 |
| `elf.json` | Elf（EN76、EN96） | 牽引和制動共用一支 `stepped` 手柄 |
| `en57.json` | EN57、EN71 | 分檔牽引、電空制動 |
| `eu07.json` | EU07、EP07、EP08 | 分檔牽引、`positions` 制動、需要按鈕的 EB 解除 |
| `et22.json` | ET22 | 分檔牽引、`range` 制動 |
| `ty2.json` | Ty2 蒸汽機車 | 沒有壓力 output、不支援常用制動的車 |

## 載入與合併

- `general.json` 定義不分車型的 topic（`trainset/*`、時間、保安裝置停用狀態等）。每個車型一個檔，只寫跟 general 不同的部分。
- 合併規則：`readings` 和 `handles` 以 key 覆蓋；`commands` 的每個屬性在車型表有值（非 null、非空陣列）時整個取代 general 的。
- 外部車型表：把 `*.json` 放進一個資料夾，用 `SimRailMqttOptions.ProfileDirectory`（CLI 是 `--profiles <dir>`）指定。同一個 `id` 的外部檔會取代內建的。
- 格式錯誤時載入會拋出 `ProfileValidationException`，訊息包含檔名和 JSON 路徑（例如 `commands.brake[1].mapping.segments`）。不認得的 `readings` 鍵、重複的 JSON 屬性、同一個指令裡重複出現的手柄也算格式錯誤。
- 多型物件（`mapping`、`emergencyRecovery` 的步驟）的 `"kind"` 必須是物件的**第一個屬性**（前面只能有 `"$comment"`）。
- **`"$comment"`**：任何物件都可以加一個字串 `"$comment"`，載入時會忽略。用來註明數值的來源，例如 `"measured 2026-12-12, simrail-mqtt-20261212-190202"`。內建車型表的每個值都有；沒有實測、取自 wiki 或遊戲宣告的值會寫明「not measured」。`"$comment"` 不是字串的話算格式錯誤。

## 頂層欄位

```jsonc
{
  "$schema": "../profile.schema.json",
  "id": "example",
  "designations": ["163"],                    // trainset/vehicle_designation 的值
  "topicPrefixes": ["physics_input_163/"],    // catalog 裡出現的車型專屬前綴
  "readings": { ... },
  "handles": { ... },
  "commands": { ... }
}
```

選擇車型表的順序（設計 5.4）：

1. 收到 `trainset/vehicle_designation` 就用 `designations` 比對（不分大小寫）。遊戲推送的有些是車型（`163`、`36wed`），有些帶車號（`EN76-022`），所以先比對完整的值，再比對「車型＋分隔符號」：`EN76` 對得上 `EN76-022`，對不上 `EN760`。
2. 還沒收到時，用 catalog 裡出現的 topic（Inputs 和 Outputs）去比對 `topicPrefixes`。`vehicle_designation` 只在 session 開場時推送，catalog 裡沒有它，所以中途才連上的話只能靠前綴。
3. 都對不上：只套用 general，`IsProfileKnown = false`，取不到的欄位回報 null，控制指令回傳 `Unsupported`。

比對的先後：內建車型表在前（依資源名稱排序），外部資料夾的在後（依檔名排序），**第一個對上的就採用**。外部檔的 `id` 跟內建的相同時，會整個取代那個內建車型表（包括它的 `designations` 和 `topicPrefixes`）；`id` 不同、但前綴或 designation 跟內建的重疊時，內建的先對上，外部的不會被選到。要改寫內建車型，外部檔請用同一個 `id`（例如 `"163"`）。

## readings：讀取欄位

`readings` 的 key 是統一欄位名稱，值是 `{ "topic", "scale", "offset", "resolution" }`。統一值 = `原始值 * scale + offset`（`scale` 預設 1，`offset` 預設 0）。只有測量值可以填 `scale` / `offset`：`speed`、`odometer`、`brakeCylinder`、`brakePipe`、`nextDistantSignalDistance`、`brakingFactor`、`mass`、`length`；填在其他欄位（開關、方向、時間、號誌）會載入失敗。`resolution` 是選填的解析度描述（例如 CD163 的速度只有整數，填 1），會出現在 `TrainState.SpeedResolution`。

可用的 key：

| 類別 | key |
| --- | --- |
| 運動 | `speed`、`odometer` |
| 煞車壓力 | `brakeCylinder`、`brakePipe` |
| 號誌 | `nextSignalDistance`、`nextSignalSpeed`、`nextSignalNextSpeed`、`nextSignalShuntingSpeed`、`nextDistantSignalDistance` |
| 列車參數 | `brakingFactor`、`mass`、`length` |
| 時間 | `timeHours`、`timeMinutes`、`timeSeconds` |
| 其他 | `isBotDriving`、`directionForward`、`directionNeutral`、`directionReverse`、`doorLeftOpen`、`doorRightOpen` |
| 保安裝置 | `shpDisabled`、`caDisabled`、`sifaDisabled`、`etcsDisabled`、`shpLamp`、`caLamp` |
| 調速器 | `speedRegulatorActive`（調速器是否開啟） |
| 停車制動 | `parkingBrakeActive`（停車制動是否開著；讀值 ≥ 0.5 = 開。有對照而且是開著時，大於 0 的 `SetTractionAsync` 和取整後不是停車的 `SetSpeedTargetAsync` 回傳 `ParkingBrakeApplied`；降低動力的指令（牽引 0、停車目標、`CoastAsync`）一律接受；未知不擋） |

`speed` 已經由 `general.json` 對照到 `trainset/speed`，車型表不用再寫：它每台車都有、一律是正值，而且 catalog 裡有目前值，中途連線時馬上就知道速度。車型專屬的 `physics_output_*/velocity` 數值相同，但中途連線時停著的車會是未知，後溜時是負值。

單位換算要寫在 `scale` / `offset` 裡，讓 `SpeedKmh` 一律是 km/h。沒有對照到的欄位回報 null（不是 0）。沒有 `odometer` 的車型，走行距離由速度積分得出，`DistanceSource = IntegratedSpeed`。

## handles：可寫入的手柄

```json
"handles": {
  "main_brake":   { "topic": "physics_input_163/main_brake", "runningValue": 4 },
  "drive_handle": { "topic": "physics_input_general/drive_handle", "runningValue": 0 }
}
```

`runningValue` 是牽引和制動都沒有需求時，手柄停的位置（空檔或運轉位置）。庫只寫 float32，不加型別 byte。

## commands：統一指令的對照

`traction` 和 `brake` 各是一串「段（segment）」。每一段把統一指令 0–1 的一部分 `[from, to]` 交給一支手柄，用該手柄的驅動方式（`mapping`）換算成寫入值。規則：

- 段要按順序排列，第一段 `from = 0`，每一段的 `from` 等於前一段的 `to`，最後一段 `to = 1`。
- `handle` 必須是 `handles` 裡宣告過的 key。
- 一個指令可以由多支手柄依序分段組成。例如制動 0–0.4 由電制手柄負責、0.4–1 由主制動手柄負責。
- **共用手柄**：同一支手柄同時出現在 `traction` 和 `brake` 裡（例如 Impuls 36WEd 的 `drive_handle`：制動 0–1 對應 0 到 -1（電制；-1.001 是 EB），牽引 0–1 對應 0 到 1）。庫會把兩邊的需求合成一個值寫入，有制動需求時制動優先、牽引視為 0。

`0–1` 代表「指令的強度」，以全常用制動或最大牽引為 1，不保證和減速度或牽引力成正比。要控制減速度的話，由使用端自己用速度變化再閉一層迴路。

### 四種驅動方式

#### 1. `range`：位置式，連續

一段或多段 `[inFrom, inTo] → [outFrom, outTo]` 的線性對應，輸入是該手柄段內的 0–1。段要依序、不重疊，第一段 `inFrom = 0`，最後一段 `inTo = 1`，中間可以有空隙（落在空隙裡的需求取下一段的起點，也就是偏向多制動）。多段的寫法處理中間不連續的情況，例如 ET22 制動：0 → 運轉（2），0.23–1 → 3–6（第 3 位已經是全制動的 23%，所以更小的需求也落在 3）：

```json
{ "kind": "range", "segments": [
  { "inFrom": 0,    "inTo": 0,   "outFrom": 2,   "outTo": 2 },
  { "inFrom": 0.23, "inTo": 1,   "outFrom": 3,   "outTo": 6 }
] }
```

#### 2. `positions`：位置式，離散

一份「位置值 → 0–1 強度」清單。`rounding` 決定怎麼選位置：

- `atLeast`（預設）：選強度不低於需求的最小位置。制動用這個：寧可多一點也不要不足。
- `nearest`：選最接近的位置。牽引的檔位通常用這個。

手柄有「停在某些值會出事」的位置時也用這個。EU07 的 `main_brake` 停在剛好 2.5 或 4.5 會排空並鎖住制動管，所以 `eu07.json` 列出每 0.2 一格的安全位置，不用 `range`。

```json
{ "kind": "positions", "rounding": "nearest", "positions": [
  { "value": 0, "level": 0 }, { "value": 1, "level": 0.5 }, { "value": 2, "level": 1 }
] }
```

#### 3. `stepped`：自動復位式（閉迴路）

手柄只有「遞減、保持、遞增」三個位置，放開會自己回到某處。庫內建閉迴路（預設約 10 Hz，`SimRailMqttOptions.ControlInterval`）：把 0–1 換算成目標回饋值 `level * feedbackMax`，依實際回饋寫入 `increase`、`hold` 或 `decrease`，在 `deadband` 內寫 `hold`。回饋值還不知道時寫 `hold`（強度 ≥ 1 除外，見下面的「全制動不調節」；另見 `unknownFeedbackMs`）。需求 0 時一律不寫 `increase`。

```json
{ "kind": "stepped", "decrease": 0, "hold": 1, "increase": 2,
  "feedback": [ { "topic": "physics_output_test/brakecyl_pressure", "weight": 1 } ],
  "feedbackMax": 3.8, "deadband": 0.05 }
```

`feedback` 是加權和：`Σ weight × topic 值`。加上選填的 `feedbackOffset`（預設 0）就是 `feedbackOffset + Σ weight × topic 值`。電制和空氣制動一起作用的車型，行駛中制動缸常常是空的，只看制動缸的話，迴路會一直加壓造成過度制動。有兩種解法：

- 看制動管：`"feedbackOffset": 5`，制動管壓力 `weight` -1，回饋就是「比 5 bar 低多少」（`e6act.json`、`traxx.json`）。
- 把電制算進去：馬達功率加上換算過的制動缸壓力（`elf.json`）。

內建的 `163.json` 只用 `brakecyl_pressure`（`feedbackMax` 6.75、`deadband` 0.3：實測滿常用制動 6.75–6.79 bar；`deadband` 0.05 時在驗收中來回 ±0.3 bar）。

這個迴路只在 `Engage()` 之後執行。

**全制動不調節**：要求的強度 ≥ 1（例如 `SetBrake(1)`；自動復位式的牽引手柄也一樣）時，一律寫 `increase` 並維持，不看回饋、也沒有緩解停滯的判斷。實際的最大值可能比 `feedbackMax` 高（CD163 實測 6.75–6.79 bar），在最大值附近調節會來回跳動。強度 < 1 時照常閉迴路。

**運轉位置（`released`，選填）**：需求 0 時直接寫這個值，不看回饋。`hold` 不是運轉位置的手柄才需要，例如 Traxx 制動閥的 3 會把制動管保持在低壓，要回到 1 才會充風；Traxx 牽引的空檔是 3。沒寫 `released` 時，需求 0 會寫 `decrease` 直到回饋接近 0，再寫 `hold`。牽引和制動共用一支 `stepped` 手柄（Elf）而且兩邊需求都是 0 時，先把制動緩解完，才回到牽引的 `released`。

**回饋未知（`unknownFeedbackMs`，選填，預設 0）**：遊戲不會重送沒變的值，所以中途連上一台停著的車時，壓力要等到手柄動過才知道。設了這個值，回饋未知時需求在 0 和 1 之間會先寫 `increase`（需求 0 寫 `decrease`），最多這麼久，之後寫 `hold`。0 表示直接寫 `hold`。

**緩解停滯（`releaseStallMs`，選填，預設 3000，必須 > 0）**：有些車放到緩解也不會降到 0，例如 CD163 自動模式停車時會保持約 1.9 bar。迴路在寫 `decrease` 的期間，如果回饋在 `releaseStallMs` 毫秒內下降沒有超過 `deadband`，就寫一次 `hold`，然後停止寫入，直到需求的值改變（例如 `SetBrake` 換了一個值；重複送同一個值不算，避免每個畫面都送 `SetBrake(0)` 時永遠停不下來）、或呼叫 `Release` 或 EB 為止。EB 解除後沒有 `Engage` 時的自動緩解（見下節）也一樣：停滯時寫一次 `hold`，自動緩解就結束，不再寫入。`increase` 方向沒有這個限制。

```json
{ "kind": "stepped", "decrease": 3, "hold": 4, "increase": 5,
  "feedback": [ { "topic": "physics_output_163/brakecyl_pressure", "weight": 1 } ],
  "feedbackMax": 6.75, "deadband": 0.3, "releaseStallMs": 3000 }
```

#### 4. `momentary`：按鈕

按鈕不是 `handles` 裡的手柄，而是 `{ "topic", "pressed", "released", "holdMs" }` 這個固定的格式，用在 `direction`、`doors` 和 EB 解除程序的 `press` / `holdUntil` 步驟。庫負責「寫 `pressed` → 等 `holdMs` → 寫 `released`」。透過 MQTT 寫入的值不會自己彈回，所以放開值一定要寫。放開值不一定是 0：EU07 和 ET22 的按鈕要寫 -1 才會放開（寫 0 仍是按著），拉桿則是放開值等於按下值，寫完停在原位（CD163 的 `direction_controller`）。

```json
"direction": {
  "forward": { "topic": "physics_input_x/direction_fwd", "pressed": 1, "released": 0, "holdMs": 200 },
  "neutral": { ... },
  "reverse": { ... }
},
"doors": {
  "openLeft":  { ... },
  "openRight": { ... },
  "close":     { ... }
}
```

`direction` 要三個方向都有；`doors` 的三個按鈕都可以省略（省略的呼叫回傳 `Unsupported`）。如果連線在按住的期間中斷，放開值不會被寫入，按鈕可能留在按下的狀態（見 README）。

## 緊急制動（EB）

```json
"emergency": { "handle": "main_brake", "value": 6 }
```

一律把指定手柄放到 EB 位置，不使用緊急制動按鈕。不同車型的 EB 手柄和值不一樣，內建車型都是實測的：`main_brake` 的 EU07/EP08/ET22 是 8、ED250 是 7、CD163 和 EN57/EN71 是 6、Traxx 和 Ty2 是 5、Dragon 2 是 4；`drive_handle` 的 Impuls 是 -1.001、Elf 是 0。Impuls 的紅色按鈕 `emergency_brake_bt` 也會制動，但同時會跳開主斷路器，所以不用。

行為：

- **鎖定**：`EmergencyBrakeAsync(true)` 不需要 `Engage()`，直接寫入 EB 手柄，之後牽引和常用制動的寫入（包括閉迴路）一律不寫，避免蓋掉 EB。
- **切斷牽引**：除了 EB 手柄之外，每支有牽引功能的手柄都寫回 `runningValue`（共用手柄也一樣）。EB 手柄本身不另外寫入。
- **解除**：只有 `EmergencyBrakeAsync(false)` 會解除。可以在行進中解除。依序執行 `emergencyRecovery`（下節），狀態走 `Active → Recovering → Off`；程序失敗（逾時、寫入失敗）停在 `RecoveryFailed`，手柄寫回 EB（就算某個步驟已經動過它），使用端可以再呼叫一次 `EmergencyBrakeAsync(false)` 重試。解除是明確指令，一律會寫入：狀態是 `Off` 時也會執行；程序執行中再呼叫一次回傳 `Ok`，不會重新開始。
- **解除後需求歸零**：解除完成時牽引和制動需求都變成 0，`Engage` 狀態不變，EB 前的需求不會再寫入。EB 期間呼叫的 `SetTraction` / `SetBrake` 回傳 `EmergencyActive`，不會被記下，要在 `Emergency` 回到 `Off` 之後再設定。有 `Engage` 時，閉迴路以制動 0、牽引 0 繼續（`stepped` 制動寫遞減）；沒有 `Engage` 的話，`range` 和 `positions` 寫到運轉位置，`stepped` 寫遞減，直到回饋接近 0（或緩解停滯，見 `releaseStallMs`）再寫保持。
- **自動緩解跨過 `Engage` 繼續**：`stepped` 制動還在緩解時呼叫 `Engage()`（包括已經 `Engage` 時再呼叫一次），緩解會繼續，直到回饋接近 0、緩解停滯，或使用端呼叫 `SetBrake` 接手為止（`Release` 和 EB 也會結束它）。這段期間調速器的撥桿維持「停車」。
- 沒有 `emergencyRecovery` 的車型表：解除時只把 EB 手柄寫回運轉位置，`TrainState.HasEmergencyRecovery = false`。
- 重新充風需要時間，解除後制動力不會馬上消失，使用端的速度控制要考慮這段延遲。

### EB 解除程序的五種步驟

`emergencyRecovery` 是一個步驟陣列，依序執行，任何一步失敗就整個失敗。

| `kind` | 欄位 | 做什麼 |
| --- | --- | --- |
| `set` | `handle`、`value` | 把手柄寫到某個值，例如運轉位置，或短暫使用充風位置 |
| `press` | `topic`、`pressed`、`released`、`holdMs` | 按一下按鈕，按住固定時間後放開 |
| `holdUntil` | `topic`、`pressed`、`released`、`until`、`timeoutMs` | 按下按鈕後一直按住，直到 `until` 條件成立才放開；逾時也會放開，並算失敗 |
| `wait` | `ms` | 等固定時間 |
| `waitUntil` | `until`、`timeoutMs` | 等到條件成立；逾時算失敗 |

條件 `{ "topic", "op", "value" }` 的 `op` 是 `eq`、`gte` 或 `lte`。如果條件 topic 只在變化時推送，而連上後從沒收到過它的值，條件視為不成立，靠逾時結束。

範例（內建 `impuls.json`，實測 `simrail-mqtt-20261212-190202`：主控制器回 0，按住 `unlock_brake_pipe` 直到 `brakepipelocked` 燈熄滅（約 4 秒），再等管壓回升（約 2 秒））：

```json
"emergencyRecovery": [
  { "kind": "set", "handle": "drive_handle", "value": 0 },
  { "kind": "holdUntil", "topic": "physics_input_impuls/unlock_brake_pipe", "pressed": 1, "released": 0,
    "until": { "topic": "physics_output_impuls/brakepipelocked", "op": "eq", "value": 0 }, "timeoutMs": 15000 },
  { "kind": "waitUntil", "until": { "topic": "physics_output_impuls/pipe_pressure", "op": "gte", "value": 4.7 }, "timeoutMs": 30000 }
]
```

CD163（內建 `163.json`，實測 `simrail-mqtt-20261212-183901`）不需要充風按鈕：制動閥推到鬆軔（3）等管壓回到 4.8 bar，再回到運轉（4）。

**解除之後要確認常用制動還有效。** 只看「管壓回來、制動缸歸零」不夠：EU07、EP08、ET22 的緩解按鈕同時會排空機車的控制風缸，太早放開的話，之後 `SetBrake` 幾乎沒有制動力。所以這兩份車型表在充風後還會繼續按住按鈕（EU07 家族是等制動缸歸零後再按 30 秒，ET22 是 40 秒），解除大約要 45 秒。新增車型時，EB 解除後要再測一次部分制動和全制動。

## tractionInterlock：牽引連鎖（選填）

有些車型制動還沒緩解就給牽引會鎖住，手柄要回空檔才解開；有些車型的線路接觸器只在第 1 檔閉合。這些都寫成一段起步程序：

```json
"tractionInterlock": {
  "feedback": "physics_output_impuls/brakecyl_pressure", "releasedAtOrBelow": 0.1,
  "releaseValue": 0.001, "unlockValue": 0, "unlockMs": 500, "reapplyGraceMs": 5000
}
```

| 車型表 | 等緩解時（`releaseValue`） | 門檻 | 解鎖（`unlockValue`、`unlockMs`） | 原因 |
| --- | --- | --- | --- | --- |
| `impuls` | 0.001 | 0.1 bar | 0，500 ms | 只有主控制器高於 0 才會緩解；空氣制動有殘壓時離開空檔會鎖住，回 0 才解開 |
| `ed250` | 0 | 0.1 bar | 0，500 ms | 制動中給牽引會鎖住 |
| `e6act`、`traxx` | 0、3（空檔） | 0.1 bar，而且電制已結束 | 不需要（0 ms） | 制動中（包括電制）給牽引會沒有動力，直到手柄回空檔 |
| `eu07`、`et22` | 0 | 0.5 bar | 1（第 1 檔），1000 ms | 接觸器只在第 1 檔閉合，直接推到高檔沒有動力 |

- 已 `Engage`、牽引需求 > 0、沒有制動需求時：

  1. `feedback` 已知而且高於 `releasedAtOrBelow`，或電制還沒結束（見 `brakingWhile`）：牽引手柄寫 `releaseValue`（緩解中）。
  2. 降到門檻以下（等於門檻也算）：寫 `unlockValue`，保持 `unlockMs` 毫秒（解鎖）。`unlockMs` 是 0 時跳過這一步。
  3. 然後寫入需求，直到需求變 0、有制動需求、`ReleaseAsync`、`Engage`、EB（包括 EB 解除），或 `feedback` 又升到門檻以上（從第 1 步重來）。
- **`reapplyGraceMs`（選填，預設 0）**：從解鎖開始算，這段時間內 `feedback` 高於門檻不會重來。Impuls 停車時主控制器回到 0，保持制動（2.3 bar）會在半秒內重新施加；它本身不會鎖牽引，給牽引後約 2 秒就緩解。沒有這段寬限的話，程序會一直在第 1、2 步之間循環，車永遠不動。
- **`brakingWhile`、`brakingReleaseMs`（選填）**：高速時有些車型只用電制，制動缸一直是空的，光看 `feedback` 看不出還在制動。`brakingWhile` 是一個條件（`topic`、`op`、`value`，和 `waitUntil` 的 `until` 相同），成立時表示車輛還在制動；`brakingReleaseMs` 是條件最後一次成立之後還要等的時間（預設 0）。沒有要求牽引時也會記錄，所以惰行一段時間後再要求牽引不必重等。條件的 topic 還沒推送過就當作沒有在制動。

  | 車型表 | 條件 | 電制消退 | `brakingReleaseMs` | 實測（2026-12-28） |
  | --- | --- | --- | --- | --- |
  | `traxx` | `motor1_actual_power_pct` ≤ -0.001 | 約 17 秒 | 10000 | 功率歸零後 6.8 秒離開空檔仍會鎖住，8.4 秒正常 |
  | `e6act` | 同上 | 約 9 秒 | 1000 | 功率歸零後在 0 停 0.4 秒就正常 |

- 要求牽引時 `feedback` 已經在門檻以下：只有在知道牽引手柄目前不在 `releaseValue` 時才直接寫需求（手柄位置來自最後一次推送或寫入的值）；手柄位置未知、或還停在 `releaseValue`（例如緩解中途重新 `Engage`、重新連線）時，先做第 2 步解鎖。
- 程序進行中 `feedback` 變成未知（或 NaN）：當作已緩解，照樣先解鎖再寫需求。程序中改變需求不會重來，解鎖結束後寫最新的需求。
- 牽引需求 0：照舊寫運轉位置。
- 程序開始時 `feedback` 未知（還沒推送過，或 NaN）不擋：已知手柄停在 `releaseValue` 就先做第 2 步，否則直接寫需求，這時仍可能被鎖住。
- 制動需求永遠優先，EB 期間不寫任何東西。程序中的牽引仍回傳 `Ok`，原因看 `TrainState.BrakeCylinderBar`。
- 只能用在牽引**只有一支手柄**、沒有 `speedRegulator` 的車型表；牽引段是 `stepped` 的話必須有 `released`（錯誤路徑 `commands.tractionInterlock`）：程序直接寫 `releaseValue` / `unlockValue`，並讀這支手柄的位置。
- 驗證：`feedback` 不能是空字串；`releasedAtOrBelow` 必須是有限值而且 ≥ 0；`releaseValue`、`unlockValue` 必填而且是有限值；`unlockMs` 選填（預設 500）、必須 ≥ 0；`reapplyGraceMs`、`brakingReleaseMs` 選填（預設 0）、必須 ≥ 0；`brakingWhile` 選填，規則和其他條件相同。錯誤路徑是 `commands.tractionInterlock.<欄位>`。
- 合併：車型表的 `tractionInterlock` 蓋過 `general.json` 的。

## speedRegulator：車上調速器（選填）

有車上調速器的車型（例如 CD163）：司機設定目標速度，車子自己控制牽引和電制。在 `commands` 裡加 `speedRegulator`：

```json
"speedRegulator": {
  "enable": { "topic": "physics_input_163/control_mode", "on": 1 },
  "setpoint": { "topic": "physics_input_163/speed_ctrl_rq", "values": [0,10,20,30,40,50,60,70,80,90,100,110,120], "releaseValue": 0, "pressMs": 1000, "repressIntervalMs": 5000 },
  "mode": { "topic": "physics_input_163/driving_mode", "stop": 0, "coast": 1, "run": 2, "start": 3, "startUntilKmh": 5, "startMs": 6000 }
}
```

- `enable`：開啟調速器的開關（寫入 `on`）。可省略。
- `setpoint`：設定速度。把 `values` 其中一個值寫入 `topic`，`pressMs` 毫秒後寫回 `releaseValue`；因為讀不到目前的設定值，每隔 `repressIntervalMs` 重按一次。`values` 必須非空、嚴格遞增、每個值 ≥ 0；`pressMs` > 0；`repressIntervalMs` > `pressMs`。
- `mode`：行駛模式撥桿。起步用 `start`，速度達到 `startUntilKmh`（≥ 0）後改 `run`；`coast` 為滑行、`stop` 為停車。選填的 `startMs`（≥ 0，預設 0）：撥桿放過 `stop` 之後，不管速度多少，至少要在 `start` 停留這麼久才改 `run`。CD163 的接觸器只在 `start` 閉合：行進中制動後直接從 `stop` 到 `run`，25 秒都沒有電流；放 `start` 約 3 秒就有（實測 2026-12-28）。從 `coast` 回 `run` 不需要。制動中（制動需求 > 0，或某支 `stepped` 制動手柄還在寫 `decrease` 緩解、沒有停滯）撥桿一律放 `stop`，緩解結束後才照上面的規則。
- `enable`、`setpoint`、`mode` 的 `topic` 都不能是空字串；除了 `enable` 和 `mode.startMs` 之外，所有欄位都必填。
- 有 `speedRegulator` 的車型表**不能**對照 `traction`（錯誤路徑 `commands.traction`）：這時 `SetTractionAsync` 回傳 `Unsupported`，牽引的對照只會被 Release 和 EB 寫入，沒有意義。
- 調速器的三個 topic（`enable`、`setpoint`、`mode`）和所有 `handles` 的 topic 兩兩不能相同（錯誤路徑 `commands.speedRegulator`）。
- 這條 topic 不重複的規則只用在有 `speedRegulator` 的車型表；沒有調速器的車型表，兩支手柄用同一個 topic 不會被擋。
- 讀值 `speedRegulatorActive` 對應調速器狀態的 topic（CD163 是 `physics_output_general/speed_ctrl_status`）。

## 新增車型的流程

1. **在遊戲裡準備**：Options → Controls → External input 開啟、重開 session，進駕駛室。
2. **看庫看到了什麼**：`srmqtt --unmapped`（連到 `127.0.0.1:1883`；用 `--host` / `--port` 改）。畫面會顯示 `TrainState` 的每個欄位和來源 topic、目前選到的車型表，以及「有推送但車型表沒對照到的 topic」，這就是要補的清單。
3. **確認 topic 和單位**：用 [`tools/mqtt-probe`](../tools/mqtt-probe/README.md)。
   - `simrail_mqtt_probe.py`（唯讀）列出 catalog 和推送的 topic。開車時加 `--duration 120 --repeat 1 --raw-log`，並操作手柄、煞車，看哪些值會變。
   - `simrail_mqtt_write_test.py` 確認遊戲接受哪些 input topic、寫入每個值的效果。只在單機或私人 session、列車靜止時使用。
   - 要確認的事：速度和距離的單位、每支手柄各個數值的意義、哪個 topic 才真的有效、EB 後要按哪個按鈕。
4. **寫 JSON**：在一個資料夾裡建立 `<車型>.json`，開頭加 `"$schema"` 指向 `profile.schema.json` 讓編輯器驗證。至少要有牽引、常用制動、緊急制動（設計 5.3 的最低要求；速度來自 `general.json`）。做不到的指令留空，不要用猜的：例如 Ty2 沒有任何壓力 output，制動閥又只有「一直排風」和「保持」，沒辦法調節，所以 `ty2.json` 的 `brake` 是空的，`SetBrakeAsync` 回傳 `Unsupported`。
5. **用外部資料夾測試**：`srmqtt --profiles <資料夾> --unmapped`，或在 `SimRailMqttOptions.ProfileDirectory` 指向它。確認 `ProfileId`、`IsProfileKnown`、各欄位有值。
6. **實測控制**：先測 `SetBrake`（寧可先確認制動方向和 EB 都正確再測牽引），確認 EB 的鎖定與解除程序在行進中和停車時都能做完。
   - 用錄檔確認車**真的動了**（`trainset/speed`），不要只看手柄值。
   - 至少測這幾種起步：剛載入、電制停車後、**EB 解除後馬上起步**（Impuls 的牽引鎖定只在這時出現）。
   - 有電制的車型，還要測**高速制動後，車還在走就馬上再要求牽引**（`SetBrake(0)` 後立刻 `SetTraction`）。Traxx 和 Dragon 2 的電制鎖定只在這時出現，停車後起步測不到；看馬達功率有沒有真的上升。
   - ED250、Impuls、Dragon 2 要先在車上的 ETCS 螢幕完成啟動，不然動幾公尺就會觸發防溜制動。
   - SHP／警醒裝置要按時確認，不然它自己的制動會混進量測結果。
7. **收錄為內建車型**：把檔案放進 `src/SimRailConnect.Mqtt/Profiles/Data/`（會以內嵌資源打包），並補上重播或單元測試。
