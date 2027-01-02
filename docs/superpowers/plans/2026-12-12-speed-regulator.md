# 車上調速器（Speed Regulator）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 讓 SimRailConnect.Mqtt 可以操作車上的調速器（CD163），提供 `SetSpeedTargetAsync`、`CoastAsync`、`HasSpeedRegulator`。

**Architecture:** 車型表新增選填的 `commands.speedRegulator`。新的純類別 `SpeedRegulatorController` 決定要寫什麼：設定速度按鍵、撥桿、自動模式開關。`ControlArbiter` 持有它，並在 EB、Release、Engage 時呼叫它。Client 在控制迴圈把目前速度傳進去，用現有的 send lock、epoch 和 dedupe 發佈寫入。

**Tech Stack:** C# net8.0、System.Text.Json、xUnit、Microsoft.Extensions.TimeProvider.Testing（`FakeTimeProvider`）。

**Spec:** `docs/superpowers/specs/2026-12-11-simrail-mqtt-library-design.md`，第 5.10 節（調速器）；5.2（控制權）和 5.7（安全）一樣適用。

## Global Constraints

- 程式庫目標框架 `net8.0`；程式庫唯一的外部套件是 MQTTnet。測試專案可以用 xUnit 和 TimeProvider.Testing。
- 每個新的 `.cs` 檔開頭：`// SPDX-License-Identifier: Apache-2.0` 加 `// Copyright (c) 2026 rinnyanneko`。
- Nullable 開啟、`TreatWarningsAsErrors` 開啟、file-scoped namespace，命名空間根是 `SimRailConnect.Mqtt`。測試專案 ImplicitUsings 關閉、全域 `using Xunit`。
- 寫入：4 bytes little-endian float，不加型別 byte。
- 未知一律是 `null`，絕不能用 0 代替。
- 只有呼叫端明確呼叫控制 API 才寫入；除了 `EmergencyBrakeAsync`，控制 API 都要先 `Engage()`。
- 現有不變量（都有測試，不能破壞）：arbiter 呼叫和發佈在同一個 client send lock 裡；arbiter 的 `read` callback 不拿 send lock；epoch 不符的寫入丟掉；EB 鎖住後只有明確的解除能放開；`Engage` 清掉所有需求；非有限值在入口就拒絕。
- 調速器的數值（設計 5.10）：設定速度可用值 0–120 間 10 的倍數；撥桿 0 停車、1 滑行、2 運轉、3 啟動；`startUntilKmh` 5；按鍵 `pressMs` 1000、`repressIntervalMs` 5000；`control_mode` 自動 = 1。

## Review Focus

1. **EB 或 Release 剛好發生在按鍵按住期間**：`speed_ctrl_rq` 必須立刻寫回放開值，不能卡在 60。
2. **目標速度 0**：放開值也是 0，所以「按 0」等於沒按；目標 0 只靠撥桿「停車」，不按鍵，也不能因為 dedupe 卡住後續的按鍵。
3. **玩家用小鍵盤改了設定速度**：庫讀不到，靠 `repressIntervalMs` 重按蓋回來；重按不能被 client 的「跟上次寫的一樣就跳過」擋掉。
4. **EB 解除之後**：調速器不能自己恢復舊目標，撥桿維持停車，直到呼叫端再呼叫 `SetSpeedTargetAsync`。
5. **速度未知（中途連上的 CD163）**：撥桿放「啟動」，不能把 null 當 0 或當成已達 5 km/h。

---

### Task 1: 車型表的 `speedRegulator` 區塊和讀值

**Files:**
- Modify: `src/SimRailConnect.Mqtt/Profiles/ProfileModel.cs`、`ProfileLoader.cs`、`ProfileValidator.cs`、`ReadingKeys.cs`、`profile.schema.json`
- Modify: `docs/profiles.md`（加一節說明 `speedRegulator`，用 spec 5.10 的 JSON 範例）
- Create: `tests/SimRailConnect.Mqtt.Tests/TestProfiles/valid/regulator.json`、`TestProfiles/regulator-bad-values.json`
- Test: `tests/SimRailConnect.Mqtt.Tests/ProfileTests.cs`

**Interfaces:**
- Produces（`SimRailConnect.Mqtt.Profiles`）：
  ```csharp
  public sealed record SpeedRegulatorDef(RegulatorEnableDef? Enable, RegulatorSetpointDef Setpoint, RegulatorModeDef Mode);
  public sealed record RegulatorEnableDef(string Topic, float On);
  public sealed record RegulatorSetpointDef(string Topic, IReadOnlyList<float> Values, float ReleaseValue, int PressMs, int RepressIntervalMs);
  public sealed record RegulatorModeDef(string Topic, float Stop, float Coast, float Run, float Start, double StartUntilKmh);
  ```
  `CommandMap` 最後加一個參數 `SpeedRegulatorDef? SpeedRegulator = null`（`CommandMap.Empty` 不變）。JSON 名稱照 spec 5.10：`commands.speedRegulator.{enable{topic,on}, setpoint{topic,values,releaseValue,pressMs,repressIntervalMs}, mode{topic,stop,coast,run,start,startUntilKmh}}`。`enable` 可省略；其他欄位都必填（跟現有「必填數字缺少就報錯」一致）。
  `ReadingKeys.SpeedRegulatorActive = "speedRegulatorActive"`，並加進 `ReadingKeys.All`。

- [ ] **Step 1: 寫測試資料。** `valid/regulator.json`：id `test-regulator`，designations `["reg"]`，topicPrefixes `["physics_input_reg/","physics_output_reg/"]`；readings `speed` → `physics_output_reg/speedometer`、`speedRegulatorActive` → `physics_output_general/speed_ctrl_status`；handle `main_brake`（topic `physics_input_reg/main_brake`，runningValue 4）；`brake` 一段 stepped 對應到 `main_brake`（release 3、hold 4、apply 5；其他欄位照 `valid/stepped-shared.json` 的寫法），`emergency` `{handle: main_brake, value: 6}`，**沒有 traction**；`speedRegulator` 用 spec 5.10 的值，但 topic 換成 `physics_input_reg/control_mode`、`physics_input_reg/speed_ctrl_rq`、`physics_input_reg/driving_mode`。`regulator-bad-values.json`：同上但 `values` 是 `[0, 20, 10]`。
- [ ] **Step 2: 寫失敗的測試。**
  - `Regulator_Loads`：載入後 `Commands.SpeedRegulator` 不是 null；`Setpoint.Values` 有 13 個、第一個 0、最後一個 120；`Mode.Start` == 3；`Mode.StartUntilKmh` == 5；`Enable!.On` == 1；`Setpoint.PressMs` == 1000。
  - `Regulator_ValuesNotAscending_Rejected`：載入 `regulator-bad-values.json` 丟 `ProfileValidationException`，`Path` == `commands.speedRegulator.setpoint.values`。
  - `Regulator_RepressNotLongerThanPress_Rejected`：`repressIntervalMs` 改成 1000（等於 pressMs），`Path` == `commands.speedRegulator.setpoint.repressIntervalMs`。（用現有測試從字串載入的方式改 JSON，不用新檔。）
  - `Regulator_MissingModeStart_Rejected`：拿掉 `mode.start`，丟 `ProfileValidationException`。
  - `Regulator_EnableOptional`：拿掉 `enable`，載入成功、`Enable` 是 null。
  - `Regulator_SpeedRegulatorActiveReadingKey_Accepted`：`ReadingKeys.All` 包含 `speedRegulatorActive`，`regulator.json` 不會因為這個讀值被拒絕。
- [ ] **Step 3: 執行，確認失敗。** `dotnet test --filter "FullyQualifiedName~ProfileTests"`
- [ ] **Step 4: 實作。** 驗證規則（`ProfileValidationException` 的 path 用上面的寫法）：`values` 非空、全部有限且 ≥ 0、嚴格遞增；`pressMs` > 0；`repressIntervalMs` > `pressMs`；`startUntilKmh` 有限且 ≥ 0；三個 topic 都不是空字串。`profile.schema.json` 和 `docs/profiles.md` 同步更新。
- [ ] **Step 5: 執行全部測試，確認通過。** `dotnet test`
- [ ] **Step 6: Commit。** `git commit -m "profiles: add optional speedRegulator block"`

### Task 2: `SpeedRegulatorController`（純邏輯）

**Files:**
- Create: `src/SimRailConnect.Mqtt/Controls/SpeedRegulatorController.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/SpeedRegulatorControllerTests.cs`

**Interfaces:**
- Consumes：Task 1 的 `SpeedRegulatorDef`；現有的 `PendingWrite(string Topic, float Value)`。
- Produces（`internal sealed class SpeedRegulatorController`，`SimRailConnect.Mqtt.Controls`，不是執行緒安全，由 arbiter 在自己的 lock 裡呼叫）：
  ```csharp
  public SpeedRegulatorController(SpeedRegulatorDef def);
  public double? TargetKmh { get; }          // 取整後的目標；null = 沒有目標
  public bool IsCoasting { get; }
  public void SetTarget(double kmh);         // kmh 已確認有限且 >= 0；往下取整到 Values，比最小值還小就用最小值；清掉 coast
  public void Coast();                       // 設 coast；目標不變
  public void Clear();                       // 目標 null、coast false；按到一半的鍵照樣在下一次 Compute 放開
  public IReadOnlyList<PendingWrite> Compute(DateTimeOffset now, double? speedKmh, bool braking);
  public IReadOnlyList<PendingWrite> Stop(DateTimeOffset now);   // EB / Release 用
  ```

**行為（spec 5.10）：**
- `Compute`：
  1. 如果正在按鍵而且 `now >= pressStart + PressMs`：寫 `ReleaseValue`，結束這次按鍵。這一步不管有沒有目標都要做。
  2. 沒有目標也沒有 coast：只回傳第 1 步的寫入。
  3. 有 `Enable` 就寫 `Enable.On`。
  4. 撥桿：`braking` → coast；`IsCoasting` → coast；目標 == 0 → stop；`speedKmh` 是 null 或 < `StartUntilKmh` → start；否則 run。沒有目標但在 coast → coast。
  5. 按鍵：目標不是 null、不是 `ReleaseValue`、現在沒在按、而且這次 `Compute` 沒有在第 1 步剛放開（放開和下一次按下要分在兩次 `Compute`，讓遊戲看得到放開）；目標跟上次按的值不同，或距離上次開始按已經 ≥ `RepressIntervalMs` → 寫目標值，開始按鍵。
  每次 `Compute` 都回傳 enable 和撥桿的寫入（不自己 dedupe；client 的 `TickAsync` 會跳過跟上次一樣的寫入）。
- `Stop`：正在按鍵就先寫 `ReleaseValue`；接著寫撥桿 `Mode.Stop`；然後 `Clear()`。不寫 enable。

- [ ] **Step 1: 寫失敗的測試。** 用 spec 5.10 的定義（topic `ctrl`、`sp`、`mode`；values 0–120 每 10；release 0；press 1000；repress 5000；mode 0/1/2/3；startUntil 5；enable on 1），時間從 `t0` 開始：
  - `SetTarget_RoundsDown`：75→70、5→0、120→120、130→120、0→0、9.99→0。
  - `Compute_NoTarget_WritesNothing`：新建立後 `Compute(t0, 0, false)` 是空的。
  - `Compute_FirstTarget_EnableStartAndPress`：`SetTarget(60)`；`Compute(t0, 0, false)` == `[ctrl=1, mode=3, sp=60]`（順序照這個）。
  - `Compute_ReleasesAfterPressMs`：接上；`Compute(t0+999ms, 0, false)` 不含 `sp`；`Compute(t0+1000ms, 0, false)` 含 `sp=0`。
  - `Compute_ModeTable`：目標 60 時，speed null → 3；4.9 → 3；5 → 2；braking → 1；`Coast()` 後 → 1；目標 0 → 0。
  - `Compute_TargetZero_NoPress`：`SetTarget(0)`；任何時間的 `Compute` 都沒有 `sp` 寫入，撥桿 = 0。
  - `Compute_RepressAfterInterval`：按完 60 並放開後，`t0+4999ms` 沒有新的 `sp=60`；`t0+5000ms` 有。
  - `Compute_TargetChange_PressesAfterCurrentRelease`：`t0` 按 60；`t0+500ms` 改成 80，`Compute` 沒有 `sp=80`；`t0+1000ms` 有 `sp=0`；`t0+1100ms` 有 `sp=80`。
  - `Stop_WhilePressing_ReleasesThenStop`：`t0` 按 60；`Stop(t0+200ms)` == `[sp=0, mode=0]`；之後 `TargetKmh` 是 null，`Compute(t0+300ms, 10, false)` 是空的。
  - `Clear_WhilePressing_StillReleases`：`t0` 按 60；`Clear()`；`Compute(t0+1000ms, 10, false)` == `[sp=0]`。
  - `NoEnable_NoEnableWrite`：`Enable` 是 null 時，`Compute` 不會寫 `ctrl`。
- [ ] **Step 2: 執行，確認失敗。** `dotnet test --filter "FullyQualifiedName~SpeedRegulatorControllerTests"`
- [ ] **Step 3: 實作。**
- [ ] **Step 4: 執行全部測試，確認通過。** `dotnet test`
- [ ] **Step 5: Commit。** `git commit -m "controls: add SpeedRegulatorController"`

### Task 3: 接進 ControlArbiter、client 和公開 API

**Files:**
- Modify: `src/SimRailConnect.Mqtt/Controls/ControlArbiter.cs`、`Controls/TrainControls.cs`、`SimRailMqttClient.cs`、`State/TrainState.cs`、`State/TrainStateBuilder.cs`（或 client 建立快照的地方）
- Modify: `README.md`（加一小段調速器用法）、`src/SimRailConnect.Mqtt.Cli/StateFormatter.cs`（顯示 `SpeedTargetKmh` 和 `SpeedRegulatorActive`，有值才顯示）
- Test: `tests/SimRailConnect.Mqtt.Tests/ControlArbiterTests.cs`、`SimRailMqttClientTests.cs`、`StateFormatterTests.cs`

**Interfaces:**
- Consumes：Task 1、Task 2。
- Produces：
  - `ControlArbiter(VehicleProfile profile, Func<string, float?> read, TimeProvider? time = null)`（null → `TimeProvider.System`）
  - `ControlArbiter.HasSpeedRegulator`、`ControlArbiter.SpeedTargetKmh`（`double?`）
  - `ControlResult ControlArbiter.SetSpeedTarget(double kmh)`、`ControlResult ControlArbiter.Coast()`
  - `IReadOnlyList<PendingWrite> ControlArbiter.Compute(double? speedKmh = null)`（現有的 `Compute()` 呼叫照舊可用）
  - `TrainControls.SetSpeedTargetAsync(double kmh)`、`TrainControls.CoastAsync()`、`bool TrainControls.HasSpeedRegulator`（沒連線或沒車型表時 false）
  - `TrainState.SpeedTargetKmh`（`double?`）、`TrainState.SpeedRegulatorActive`（`Reading<bool>?`，讀值 `speedRegulatorActive` 非 0 = true）

**行為（spec 5.10）：**
- `SetSpeedTarget` / `Coast`：沒 Engage → `NotEngaged`；車型表沒有調速器 → `Unsupported`；EB 不是 Off → `EmergencyActive`，**不記下目標**；否則交給 controller，回傳 `Ok`。`SetSpeedTarget` 的 kmh 非有限或 < 0 → `ArgumentOutOfRangeException`（TrainControls 和 arbiter 都檢查，跟現有 `RequireFinite` 一樣）。
- `Engage`：另外呼叫 controller 的 `Clear()`。
- `Compute(speedKmh)`：EB 不是 Off 時照舊回傳空；Engaged 時，在現有寫入之後加上 `controller.Compute(now, speedKmh, braking: brakeDemand > 0)`。沒 Engage 時（包含 auto-release）不呼叫 controller。
- `EmergencyWritesLocked`（EB 和 RecoveryFailed 共用）：最後加上 `controller.Stop(now)`。
- `Release`：在現有寫入之後加上 `controller.Stop(now)`（EB 不是 Off 時也要加，按住的鍵必須放開）。
- Client：建立 arbiter 時傳入自己的 `TimeProvider`；`TickAsync` 把目前快照的 `SpeedKmh?.Value` 傳給 `Compute`。`SetSpeedTargetAsync` / `CoastAsync` 跟 `SetDemand` 一樣只改狀態，寫入交給控制迴圈；成功後 `RebuildAndRaise()`，讓 `SpeedTargetKmh` 更新。

- [ ] **Step 1: 寫失敗的 arbiter 測試**（用 `valid/regulator.json` 和 `FakeTimeProvider`）：
  - `Regulator_SetTarget_RequiresEngage`：沒 Engage → `NotEngaged`。
  - `Regulator_Unsupported_WithoutBlock`：`valid/client-range.json` → `SetSpeedTarget(60)` 和 `Coast()` 都是 `Unsupported`；`HasSpeedRegulator` false。
  - `Regulator_SetTraction_Unsupported`：`regulator.json` 的 `SetTraction(0.5)` → `Unsupported`。
  - `Regulator_Compute_WritesThroughController`：Engage、`SetSpeedTarget(60)`、`Compute(0)` 含 `physics_input_reg/control_mode=1`、`physics_input_reg/driving_mode=3`、`physics_input_reg/speed_ctrl_rq=60`。
  - `Regulator_BrakeDemand_Coasts`：接上，`SetBrake(0.3)`，`Compute(30)` 含 `driving_mode=1`。
  - `Regulator_EmergencyOn_StopsAndReleasesKey`：按鍵中 `EmergencyOn()` 的寫入含 `main_brake=6`、`speed_ctrl_rq=0`、`driving_mode=0`；`SpeedTargetKmh` 是 null。
  - `Regulator_DuringEmergency_TargetRejected`：EB 中 `SetSpeedTarget(60)` → `EmergencyActive`；解除完成後 `Compute(10)` 沒有 `speed_ctrl_rq` 也沒有 `driving_mode` 寫入。
  - `Regulator_Release_WritesStop`：Engage、`SetSpeedTarget(60)`、`Compute(0)`、`Release()` 的寫入含 `driving_mode=0` 和 `speed_ctrl_rq=0`。
  - `Regulator_Engage_ClearsTarget`：設 60 後再 `Engage()`，`SpeedTargetKmh` 是 null。
  - `Regulator_NonFiniteOrNegative_Throws`：NaN、∞、-1 都丟 `ArgumentOutOfRangeException`。
- [ ] **Step 2: 寫失敗的 client 測試**（照 `SimRailMqttClientTests` 現有用 `FakeTransport` + `FakeTimeProvider` 的方式，designation `reg`，catalog 要有 `physics_input_reg/` 的 input）：
  - `Regulator_EndToEnd_PressAndRelease`：Ready 後 Engage、推 `physics_output_reg/speedometer` = 0、`SetSpeedTargetAsync(60)` → `Ok`；跑過控制迴圈後已發佈 `control_mode=1`、`driving_mode=3`、`speed_ctrl_rq=60`；時間前進 1 秒後已發佈 `speed_ctrl_rq=0`；`Current.SpeedTargetKmh` == 60。
  - `Regulator_SpeedAbove5_Runs`：接上，推速度 10 → 發佈 `driving_mode=2`。
  - `Regulator_Repress_NotDeduped`：接上，時間再前進到距離第一次按 5 秒 → 又發佈一次 `speed_ctrl_rq=60`。
  - `Regulator_ActiveReading`：推 `physics_output_general/speed_ctrl_status` = 1 → `Current.SpeedRegulatorActive.Value` 是 true。
  - `HasSpeedRegulator_ReflectsProfile`：`reg` 是 true；沒連線時 false。
- [ ] **Step 3: 寫 `StateFormatterTests`**：有 `SpeedTargetKmh` 時輸出含目標速度；沒有時不出現這一行。
- [ ] **Step 4: 執行，確認失敗。** `dotnet test`
- [ ] **Step 5: 實作。** README 加 `HasSpeedRegulator` / `SetSpeedTargetAsync` / `CoastAsync` 的用法，並寫明：目標往下取整到 10 的倍數、目標 0 只把撥桿放停車、EB 解除後要重新設定目標。
- [ ] **Step 6: 執行全部測試，確認通過。** `dotnet build SimRailConnect.sln`（0 warning）和 `dotnet test`
- [ ] **Step 7: Commit。** `git commit -m "add speed regulator control (SetSpeedTargetAsync, CoastAsync)"`
