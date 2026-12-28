# SimRailConnect.Mqtt 實機測試清單（Task 16）

這份清單用來在遊戲裡回答設計文件第 7 節的問題，並補錄重播測試缺少的三種錄檔。結果填在每一節的「結果」欄位；錄檔放在 `mqtt-dumps/`（工具預設位置），回報時告訴我檔名就好。

**狀態（2026-12-28）：** 全部項目都有結果，所有內建車型的驗收在第 D 節。2026-12-28 的測試都在單機的 Żmigród 測試環線（教學「在 Żmigród 進行車輛測試」，可以任選車型，環線有綠燈）；INT9 和 KU1 不在遊戲的伺服器清單裡，沒有測。多人伺服器只在 INT6 用一台 EN98A 測過，結果在第 D 節最後。

**錄檔：** 2026-12-12 的原始錄檔和舊的 `tests/fixtures/` 隨未推送的舊分支遺失，下面提到的檔名只剩紀錄。現在的 `tests/fixtures/` 是從 2026-12-28 的單機錄檔剪出來的；`mqtt-dumps/` 不進版本控制。

## 0. 準備

- 本清單的「Impuls」都是指 36WEd（遊戲裡只有這一款；設計文件舊稱 Impuls 2），topic 前綴是 `physics_input_impuls/`、`physics_output_impuls/`。
- 遊戲設定裡啟用 MQTT（127.0.0.1:1883）。
- 所有指令都在 repo 根目錄用 PowerShell 執行，只需要 Python 3（工具只用標準函式庫）。
- **寫入測試一律在停車、單機或沒有其他玩家受影響的情況下做。** `simrail_mqtt_write_test.py` 寫完會把原值寫回去，除非加了 `--no-restore`。
- 每次測試開始前，先用口頭或文字記下「現在車上手柄在哪一格、儀表顯示多少」，事後對照錄檔比較快。

常用指令：

| 用途 | 指令 |
|---|---|
| 錄開場（先執行，再進遊戲） | `python tools/mqtt-probe/simrail_mqtt_probe.py --wait --duration 60 --repeat 5 --raw-log` |
| 錄行駛／觀察手柄值 | `python tools/mqtt-probe/simrail_mqtt_probe.py --duration 120 --repeat 1 --raw-log --live` |
| 寫入測試 | `python tools/mqtt-probe/simrail_mqtt_write_test.py --test <topic>=<value> --settle 3` |
| 庫的即時檢視（唯讀） | `dotnet run --project src/SimRailConnect.Mqtt.Cli -- --unmapped` |

`--repeat 1` 會每秒重新要 catalog，因為遊戲不會主動推送 input 的值，只有 catalog 裡的 `CurrentValue` 看得到手柄位置。

---

## A. 補錄三種錄檔

### A1. Impuls session 開場

1. 停在主選單，先執行「錄開場」指令。
2. 進伺服器，選 Impuls（36WEd），等到能操作為止。
3. 錄完 60 秒自動結束。

結果（2026-12-12）：`simrail-mqtt-20261212-104115.jsonl` → `tests/fixtures/impuls-session-start.jsonl`；`vehicle_designation` = `36wed`；catalog 在進入後約 15 秒才有 input（前 3 次是 0 input），designation 約 12 秒推送。
另錄到一段 EN76-022（`simrail-mqtt-20261212-103907.jsonl` → `tests/fixtures/elf-session-start.jsonl`），前綴是 `elf_34we`。

### A2. 換車（回主選單換另一種車）

多人伺服器不能在 session 中直接換車，所以這裡錄「回主選單、改選另一種車型再進入」。

1. 開著 CD163（或 Impuls），執行 `python tools/mqtt-probe/simrail_mqtt_probe.py --wait --duration 300 --repeat 5 --raw-log`。
2. 回主選單，改選另一種車型（Impuls ↔ CD163）進入，等到能操作。
3. 如果工具在 broker 消失時直接結束，記下來，並在進遊戲前再執行一次「錄開場」指令。

結果（2026-12-12）：36WEd → CD163。回主選單時工具結束，所以分成兩段：`simrail-mqtt-20261212-104740.jsonl` → `tests/fixtures/vehicle-change-1-impuls.jsonl`、`simrail-mqtt-20261212-104934.jsonl` → `tests/fixtures/vehicle-change-2-163.jsonl`。離開前最後一次 catalog 是 0 input，接著 broker 消失。CD163 的 `vehicle_designation` = `163`，進入後約 13.6 秒推送。

**可選：** 單機任務如果有換車或換端（換駕駛室），用同一個指令錄一段，看 `trainset/name`、`vehicle_designation`、catalog 前綴有沒有變。

結果（2026-12-28）：單機「重新開始」任務。同一車型時 broker 連線不中斷，也不會再推送 `vehicle_designation`，唯一的跡象是 catalog 的 input 先消失再出現（`tests/fixtures/restart-same-vehicle-163.jsonl`）；換車型時會推送新的 designation（`vehicle-change-impuls-163.jsonl`）。換端沒有測。

### A3. 斷線重連（同一台車）

1. 開著車，執行 `python tools/mqtt-probe/simrail_mqtt_probe.py --wait --duration 300 --repeat 5 --raw-log`。
2. 回主選單（broker 可能會消失），再進同一台車。
3. 回主選單時工具會結束（A2 已確認），進遊戲前再執行一次「錄開場」指令，錄第二段。

結果（2026-12-12）：CD163。`simrail-mqtt-20261212-105328.jsonl` → `tests/fixtures/reconnect-1-163.jsonl`（行駛到回主選單，最後一次 catalog 是 0 input）、`simrail-mqtt-20261212-105408.jsonl` → `tests/fixtures/reconnect-2-163.jsonl`（重新進入，`vehicle_designation` = `163`，約 11.6 秒推送；`trainset/name` 是新的 GUID，速度一開場就推送 119、120）。

---

## B. 第 7 節的問題

### B1. 速度與里程單位（§7.1）

**Impuls：** A1 錄檔已初步回答：把 `velocity` 當 km/h 積分，和 `odometer` 的增量（公尺）相差 1%（230.2 m 對 228.3 m），所以 `velocity` 是 km/h、`odometer` 是公尺。EN76 的 `elf_34we` 也一樣。下面的定速測試只是再確認儀表顯示，可以跳過。
1. 執行「錄行駛」指令。
2. 用定速（建議 60 km/h，看儀表）跑滿 60 秒，期間不要加減速。
3. 錄檔裡會有 `physics_output_impuls/velocity` 和 `physics_output_impuls/odometer`。

結果（2026-12-28，36wed-001）：`velocity` 積分 671.5 m，`odometer` 增加 671.0 m（差 0.07%），所以是 km/h 和公尺。`trainset/speed` 和 `velocity` 相同，每台車都有，而且 catalog 有目前值，所以所有車型表的速度都改用 `trainset/speed`。

**CD163：** 同樣做一次，看 `physics_output_163/speedometer`。

結果（2026-12-12，`simrail-mqtt-20261212-105113.jsonl`）：遊戲 UI 顯示 120 km/h，車上速度表顯示 119。`speedometer` 是整數 km/h，對應的是車上速度表：重連錄檔裡它推送 120 之後又推送 119；用 `next_signal_distance` 的減少量推算，120 秒內平均 118.5 km/h，也比較接近 119。看起來是無條件捨去，所以實際速度可能比 `speedometer` 快到 1 km/h。
**注意：** 定速期間 `speedometer` 完全沒有推送（只在值變化時推送），catalog 裡 output 的 `CurrentValue` 也是空字串。所以中途連上一台定速行駛的 CD163，速度會一直是未知（null），直到速度改變為止。Impuls 的 `velocity` 是浮點數、幾乎一直在變，沒有這個問題。
**已解決（2026-12-28）：** CD163 改用 `trainset/speed`（浮點數，行駛中每秒約 10 次，中途連線馬上有值）。

### B2＋B3. 制動與牽引手柄（§7.2、§7.3）

不用一格一格記數值。只要**錄下整段操作**，我會從錄檔對照「手柄值 ↔ 制動缸壓力」。`--repeat 1` 每秒會拿到一次手柄的 `CurrentValue`，所以動作放慢就好。

**第一步：手柄掃描（只錄，不寫入）。** 每台車做一次，停車、手煞車或主制動先施加：

1. 執行 `python tools/mqtt-probe/simrail_mqtt_probe.py --duration 180 --repeat 1 --raw-log`。
2. 依下面的順序操作，每個動作之間停 5 秒，邊做邊用紙或手機記下「第幾秒做了什麼」：
   - **無段手柄（例如 Impuls 的 `drive_handle`）：** 從中立慢慢推到全牽引 → 回中立 → 慢慢拉到最大制動 → 回中立。各花大約 10 秒推完，不用停在特定位置。
   - **自動復位式制動閥（例如 Impuls、CD163 的 `main_brake`：緩解／保持／制動）：** 先放在「制動」位 5 秒 → 「保持」5 秒 → 「制動」直到壓力不再上升 → 「緩解」直到壓力歸零。**不要推到 EB**（B4 另外測）。
   - **分段式牽引（CD163 的 `main_controller`）：** 從 0 一格一格往上推到最高，每格停 3 秒，再一格一格回 0。
   - 如果有電制手柄（CD163 的 `ed_brake`），也照無段手柄的方式掃一次。
3. 錄完告訴我檔名和你記的時間點。

結果：

| 車型 | 檔名 | 操作時間點備註 |
|---|---|---|
| Impuls（36WEd） | `simrail-mqtt-20261212-185844`、`-190202`；`rec-20261228-104401` | 結果寫在 `impuls.json` 的 `$comment` |
| CD163 | `simrail-mqtt-20261212-165017`、`-183901`；`rec-20261228-104401` | 結果寫在 `163.json` 的 `$comment` |

**第二步：寫入測試。** 我看完錄檔後會給你確切的指令（要寫哪個 topic、什麼值）。目的是確認：general 和車型專屬的 topic 哪個有效、寫入後畫面上的手柄會不會跟著動。

結果：有車型專屬手柄 topic 的車（Impuls、CD163、EN57/EN71、ET22）用車型專屬的；其他車型用 `physics_input_general/`。Impuls 實測寫 general 的 `main_brake` 沒有反應。

### B4. 緊急制動（§7.4）

停車。每次只測一個，測完手動恢復到可行駛：

```powershell
python tools/mqtt-probe/simrail_mqtt_write_test.py --allow-dangerous --test physics_input_general/emergency_brake_button_flag=1 --settle 5
python tools/mqtt-probe/simrail_mqtt_write_test.py --allow-dangerous --test physics_input_impuls/emergency_brake_bt=1 --settle 5
python tools/mqtt-probe/simrail_mqtt_write_test.py --allow-dangerous --test physics_input_general/main_brake=<B2 量到的 EB 值> --settle 5
```

結果：

| topic | Impuls 有效？ | CD163 有效？ | 寫回原值後 EB 會不會自己解除 |
|---|---|---|---|
| `emergency_brake_button_flag` | 否 | 否（行駛中和停車都沒有作用） | — |
| `emergency_brake_button` | 否 | 否（停車） | — |
| `emergency_brake_bt`（Impuls） | 是：1 按下、-1 放開，2 秒內排空制動管；**同時跳開主斷路器**，之後方向只能切空檔 | — | 不會，要回 0 並按 `unlock_brake_pipe` |
| EB 位 | 是：`drive_handle` -1.001 | 是：`main_brake` 6 | 不會，要執行解除程序 |

（Impuls 是 2026-12-28 測的；CD163 的 flag 是 2026-12-12 行駛中和 2026-12-28 停車時。）庫只用 EB 位。

### B5. 手動操作和 MQTT 寫入的衝突（§7.5）

1. 執行「錄行駛」指令。
2. 用 `--no-restore` 寫入一個制動值：`python tools/mqtt-probe/simrail_mqtt_write_test.py --no-restore --test physics_input_impuls/main_brake=<某制動格> --settle 3`
3. 接著用鍵盤把手柄往緩解推一格，再看 catalog 裡的值。
4. 再寫一次 MQTT，看手柄是不是又跳回去。

結果（2026-12-28）：後做的動作算數。手動移動手柄後，遊戲不會推送新位置（只有 catalog 查得到）；庫不會重送沒有改變的需求，所以手柄會停在手動的位置，直到需求改變。沒有測：搖桿，以及用滑鼠拖動 `drive_handle`。

### B6. 門和方向（§7.6，可選，沒測就不寫進車型表）

- Impuls：在月台上，分別寫 `physics_input_impuls/door_left=1`、`door_right=1`、`door_close=1`，以及 `direction_rq` 的幾個值。
- CD163：`physics_input_163/direction_controller` 的各個值（先用鍵盤量，再寫）。

結果（2026-12-28，停車）：
- Impuls 方向：`direction_rq` 1 前進、2 空檔、-1 後退，再寫 0 放開；燈號 `direction_forward`、`direction_neutral`、`direction_backward` 馬上跟著變。主斷路器跳開時只接受空檔。已收錄。
- CD163 方向：`direction_controller` 1 前進、0 空檔、-1 後退，是拉桿，寫完停在原位；沒有 output。前後各開了約一公尺確認。已收錄。
- Impuls 門：`door_left`／`door_right` 按住約 4 秒，`door_*_allowed` 會亮約 15 秒（按 0.5 秒只會閃）；`door_close` 熄滅。**沒有看到門是否真的打開**（測試環線沒有月台），所以沒有收錄，`SetDoorsAsync` 回傳 `Unsupported`。

### B7. CD163 電制回饋（§7.7）

行駛中用電制（`ed_brake`）減速，錄行駛，看 `physics_output_163/ed_pressure` 和 `brakecyl_pressure` 的變化。再只用空氣制動做一次。

結果（2026-12-28）：只用 `brakecyl_pressure` 就夠。28 km/h 時要求 30%，制動缸保持 1.97 bar（目標 2.0）。`ed_pressure` 會跟著制動缸上升（停車 60% 時制動缸 4.0、`ed_pressure` 2.2），不需要另外算進回饋。

### B8. EB 解除程序（§7.8，最重要）

每種車型做一次：

1. 停車，執行「錄行駛」指令（`--duration 180`）。
2. 用鍵盤觸發 EB（手柄推到 EB 位）。
3. 照遊戲裡正常的方式解除：把手柄拉回運轉位、按充風按鈕（Impuls 要按住直到燈滅）。**每個動作之前大聲數秒或記下時間。**
4. 等制動缸壓力完全降下來。

結果：

| | Impuls | CD163 |
|---|---|---|
| 解除的動作順序 | `drive_handle` 0 → 按住解鎖按鈕 → 等充風 | `main_brake` 3 → 等充風 → 4 |
| 充風按鈕是哪個鍵／哪個 topic 有變化 | `physics_input_impuls/unlock_brake_pipe` | 不需要 |
| 要按住多久（或按到哪個燈滅） | 1–4 秒，到 `brakepipelocked` 熄滅 | — |
| 燈的 output topic（如果找得到） | `physics_output_impuls/brakepipelocked` | — |
| 從開始解除到制動缸壓力歸零幾秒 | 約 18 秒（空檔時停在 2.3 bar 的保持制動） | 自動模式停在約 2 bar 的保持制動，約 13 秒 |
| 行進中能不能解除 | 能（EN98A，12 km/h） | 能（24 km/h） |

其他車型的解除程序寫在各車型表的 `emergencyRecovery` 和 `$comment`。

結果（CD163，2026-12-12）：
- 制動閥位置（`physics_input_163/main_brake`）：0 過充、1 強制鬆軔、2 停用、3 鬆軔、4 運轉/保持、5 緊軔、6 緊急緊軔。經過 2 時 `brake_cutout_lamp` 會亮。
- 手動模式（`simrail-mqtt-20261212-183901.jsonl`）：83 km/h 推到 6，管壓降到 0.45，21 秒停車。解除：直接推到 3（鬆軔），也可以同時按住 `release_brakes`，等管壓回到約 4.9 bar（推到 1 時大約 7 秒）再回到 4。不需要充風按鈕。
- 自動模式（`simrail-mqtt-20261212-171046.jsonl`）：停車且撥桿在「停車」時，退回 4 會自動卸壓到約 1.9 bar 的保持制動。

- CD163 自動模式、停車、撥桿在「停車」（`simrail-mqtt-20261212-210545.jsonl`）：`main_brake` 推到 3（鬆軔）甚至 1（強制鬆軔），制動缸都維持約 1.9 bar，車不會動。程式庫的緩解在 3 秒沒下降後改寫 4 並停止寫入（`releaseStallMs`）。

結果（Impuls 36WEd，2026-12-12）：
- 只有 `physics_input_impuls/*` 有效：寫 `physics_input_impuls/main_brake=4` 制動缸升到 1.6 bar；寫 `physics_input_general/main_brake=4` 沒有反應（`simrail-mqtt-write-20261212-190343`、`190356`）。
- `drive_handle`：0 到 1 牽引、0 到 -1 電制、拉到底 -1.001 是 EB（使用者確認）。
- 制動閥 `main_brake`：0 過充、1 運轉、2 煞車減小、3 煞車保持、4 煞車增大、5 緊急緊軔。
- EB 解除（`simrail-mqtt-20261212-190202.jsonl`）：`drive_handle` 回 0 → 按住 `unlock_brake_pipe` 直到 `brakepipelocked` = 0（約 4 秒）→ 管壓約 2 秒回到 4.8 bar，制動缸約 18 秒歸零。
- CD163 的 `physics_input_general/emergency_brake_button_flag=1` 行駛中沒有作用（`simrail-mqtt-write-20261212-183851`）。

### B9. CD163 TASC 精度（§7.9）

用 CD163 開往一個紅燈或月台停車點，從約 1 km 外開始錄（`--duration 300 --repeat 1 --raw-log`），正常停車，停好後記下車頭和停止標或號誌的距離（目測就好）。我會用錄檔比較積分速度和 `next_signal_distance` 的變化。

結果（2026-12-28，`rec-20261228-104401`）：以 `trainset/speed` 積分 611 m，和 `next_signal_distance` 的變化差 0.0–0.42 m，足夠 TASC 使用。車上速度表 `speedometer`（整數）在 90 m 內最多差 5.6 m，所以不用。

---

## C. v1 實機驗收（車型表寫好後再做）

結果：
- CD163：通過（2026-12-12，用 `samples/SimRailConnect.Mqtt.Sample`）。第一次驗收發現 EB 解除後會接回 EB 前的制動、全制動在 6.45–6.79 bar 來回跳；修正後（EB 解除後需求歸零、全制動直接寫緊軔、deadband 0.3）重測通過。`s 0` 只切斷牽引，符合預期。
- Impuls 36WEd：通過（2026-12-28）。停車制動開著時 `t` 回傳 `ParkingBrakeApplied`、主控制器不動；電制停車後可以再起步。
- **驗收時發現並修正的錯誤：** Impuls 在 EB 解除後馬上起步會鎖住牽引（主控制器在 0.3、制動缸 0，車不動）。空氣制動還有殘壓時離開空檔就會鎖住，之後制動缸歸零也沒用，要回 0 才解開。程序現在是 0.001 → 制動缸降到 0.1 bar 以下 → 回 0 保持 500 ms → 需求，而且解鎖後 5 秒內不因保持制動回升而重來。修正後三次起步都成功，其中兩次在 EB 解除後馬上起步（EN98A-006）。

1. `dotnet run --project src/SimRailConnect.Mqtt.Cli`：開 Impuls 和 CD163 各一次，確認狀態到 Ready、車型名稱正確、速度和儀表一致、號誌速度和距離合理、時間正確。
2. 用 `samples/` 的小程式（Task 16 第二階段會寫好）依序呼叫 `SetTraction`、`SetBrake`、`EmergencyBrakeAsync(true)`、`EmergencyBrakeAsync(false)`，確認車真的有反應、EB 解除程序能跑完。

結果：

| 項目 | Impuls | CD163 |
|---|---|---|
| 狀態到 Ready、車型正確 | 是 | 是 |
| 速度與儀表一致 | 是 | 是 |
| 號誌、時間正確 | 是 | 是 |
| 牽引有反應 | 是 | 是（調速器） |
| 制動有反應 | 是 | 是 |
| EB 施加 | 是 | 是 |
| EB 解除完成 | 是，停車和行進中 | 是 |

CD163 停車或定速時速度未知的限制，已經改用 `trainset/speed` 解決（見 B1）。

---

## D. 所有內建車型的驗收（2026-12-28，單機 Żmigród 測試環線）

都經由這個庫操作（`samples/SimRailConnect.Mqtt.Sample`）。速度是錄檔裡 `trainset/speed` 的最大值。

| 車 | 最高速度 | 施加 EB 時的速度 | EB 解除後再起步 | 備註 |
| --- | --- | --- | --- | --- |
| 36wed-001 | 65 km/h | 46 km/h | 是 | 需要先啟動 ETCS，制動閥要先推到運轉位 |
| EN98A-006 | 27 km/h | 20 km/h | 是，制動缸還有 2.3 bar 時 | 需要先啟動 ETCS |
| 163_021-9 | 54 km/h | 26 km/h（2026-12-12：83 km/h） | 是 | 行進中解除；前進和後退 |
| ED250-001（量測：ED250-018） | 46 km/h | 40 km/h | 是 | 需要先啟動 ETCS |
| E6ACTa-014 | 73 km/h | 40 km/h | 是 | 需要先啟動 ETCS |
| E6ACTadb-027 | 46 km/h | 40 km/h | 是 | 需要先啟動 ETCS |
| ET25-002 | 63 km/h | 38 km/h | 是 | 需要先啟動 ETCS |
| E186-133、E186-134 | 86 km/h | 36 km/h | 是 | |
| EU43-002 | 70 km/h | 33 km/h | 是 | |
| BR285-121 | 70 km/h | 37 km/h | 是 | 柴油；回報的車型名稱是 `E186` |
| EN76-006 | 50 km/h | 48 km/h | 是 | |
| EN96-001 | 48 km/h | 40 km/h | 是 | |
| EN57-009 | 47 km/h | 30 km/h | 是 | |
| EN71-004 | 37 km/h | 36 km/h | 是 | |
| EU07-096、EU07-001 | 41 km/h | 39 km/h | 是 | EB 後常用制動正常（40% → 1.7 bar，全制動 4.07 bar） |
| EP07-135 | 39 km/h | 39 km/h | 是 | EB 後常用制動正常（40% → 1.74 bar，全制動 4.07 bar） |
| EP08-001 | 42 km/h | 26 km/h | 是 | EB 後常用制動正常（40% → 1.83 bar，全制動 4.12 bar） |
| ET22-1163 | 35 km/h | 35 km/h | 是 | EB 後全制動 4.04 bar；牽引要逐級加（直接給 30% 過載繼電器會跳脫） |
| Ty2-70 | 27 km/h | 25 km/h | 是 | 沒有常用制動（`Unsupported`） |

高速電制後，車還在走就立刻要求牽引（2026-12-28，單機，錄檔 `rec-20261228-172954`；EB 和起步之外另外測的項目，因為 Traxx 和 Dragon 2 在這裡會鎖住牽引）：

| 車 | 制動時的速度 | 結果 | 車型表的處理 |
| --- | --- | --- | --- |
| Traxx（EU43-002、BR285-121） | 45–70 km/h | 會鎖住，要等電制結束後再約 8 秒 | `brakingWhile`，`brakingReleaseMs` 10000；修正後約 28 秒自動恢復動力 |
| Dragon 2（ET25-002、E6ACTadb-027、E6ACTa-014） | 45–51 km/h | 會鎖住，要等電制結束 | `brakingWhile`，`brakingReleaseMs` 1000；修正後約 9 秒自動恢復動力 |
| CD163（163_021-9） | 45 km/h | 撥桿從停車直接到運轉沒有動力（觀察 25 秒） | `mode.startMs` 6000；修正後從 30 回升到 54 km/h |
| EN76-006 | 50 km/h | 不會鎖，2.6 秒後有動力 | 不用處理 |
| ED250-001 | 45 km/h | 不會鎖，制動缸歸零後從 24 回升到 40 km/h | 不用處理 |
| 36wed-001 | 47 km/h | 不會鎖，2 秒內從 42 回升到 47 km/h | 不用處理 |

沒有測：

- **36WEa**：和 36WEd 是同款車的不同版本（使用者，2026-12-28），清單上沒有這個編號的車。
- **Vectron**：遊戲有宣告 topic，但沒有列車使用。沒有車型表。
- **多人伺服器的其他車型**：只測過 EN98A（見下一節），機車拉車列沒有測。
- **長編組**：機車都是單機車頭。車列越長，充風越久；解除程序的逾時已經放寬（EU07、EP08、ET22 是 180 秒），Ty2 是固定時間，會不夠。

### D2. 多人伺服器 INT6（2026-12-28，EN98A-004，車次 22368，錄檔 `rec-20261228-214853`）

遊戲的車次清單把這台車寫成「EN98A (37WEa)」，所以 37WEa 就是 EN98A 的型號。

| 項目 | 結果 |
| --- | --- |
| 讀取 | 正常，速度和號誌與 HUD 一致；制動缸在數值第一次改變之前是未知 |
| 起步、加速、定速 | 正常，最高由庫控制到 105 km/h |
| 電制 | 正常，從 120 km/h 開始（HUD 顯示 -83%） |
| 58 → 38 km/h 電制後立刻要求牽引 | 不會鎖，約 2 秒後開始加速 |
| 行進中 EB（22 km/h、70 km/h） | 1 秒後制動管約 1 bar，3 秒內排空，車停下 |
| EB 解除 | 10 秒內回到 `Off`，接著能起步 |
| 進站停車（Rejowiec） | 正常，和設定的停車點差約 4 m；沒有開門，HUD 之後仍把 Rejowiec 列為下一站 |
| AI 駕駛關掉之後的控制 | 修正前**沒有作用，包括 EB**，要有新的 MQTT 連線才恢復；修正後庫自動恢復，見下 |

AI 駕駛和 MQTT 輸入：

- AI 開著時，寫入沒有作用，而且會讓 catalog 裡 82 個 input 的 `CurrentValue` 全部變成空字串。沒有人寫入的話，數值都在，關掉 AI 後可以直接控制（`rec-20261228-224040`，兩次）。
- 變成空的之後，AI 關掉也仍然是空的，寫入一樣沒有作用：95 km/h 時的 -0.7 和 -1.001（EB）、17 km/h 時的 -1.001、120 km/h 時的 -0.4 和 -0.5 都被忽略，警惕裝置的確認也是。最長觀察到 60 秒都沒有恢復，靜止也不會恢復。
- 有新的 MQTT 用戶端連上時，0.2 秒內 82 個 input 全部恢復，原本就連著的用戶端也能寫入。新用戶端不需要訂閱或發布任何東西（42 km/h 時分步驟測過；120 km/h 時用已經連著的庫再確認一次）。
- 用 `is_bot_driving` 從 1 變 0 可以知道 AI 關掉了。
- AI 制動時把制動閥（`main_brake`）放在 3，行駛時放在 1。在 3 的時候接手，要先推到運轉位（1）；沒有推的那次，EB 解除以 `RecoveryFailed` 結束（制動管只充到約 3 bar），重新開 AI 後才解開。
- 關掉 AI 後，超過約 10 km/h 時警惕裝置約 1 秒就會觸發，再過 4.5 秒自動制動。庫不會替使用端確認。

修正後的庫（同一台車，`rec-20261228-224040`、`rec-20261228-225220`，庫在 AI 關掉之前就連著，沒有其他新連線）：

| 情況 | 結果 |
| --- | --- |
| AI 駕駛中沒有寫入，關掉後要求減速（120、94 km/h） | 0.15 秒內寫入並生效，不需要額外連線 |
| AI 駕駛中要求 EB，71 km/h 時關掉 AI | 0.3 秒後 input 恢復，EB 自動再寫入，制動管鎖定，車停下 |
| AI 駕駛中要求 50% 制動，120 km/h 時關掉 AI | 0.2 秒後 input 恢復，-0.5 自動再寫入並生效 |

第二列之後，庫又改成「AI 關掉就重寫鎖定的 EB」。下面用最終版本（`f63f2fe`）補測，錄檔 `rec-20261228-225220`：

| 情況 | 結果 |
| --- | --- |
| AI 駕駛中要求 EB，67 km/h 時關掉 AI | 0.34 秒後 input 恢復，EB 立刻再寫入，0.40 秒時制動管鎖定，車停下 |
| 靜止時鎖定 EB，再開 AI（AI 自己解開後開走），61 km/h 時關掉 AI | input 一直都在，AI 關掉的同時 EB 就再寫入，0.1 秒後制動管鎖定，車停下 |
| 上面兩次停車後解除 EB（制動閥在運轉位） | 都回到 `Off` |
