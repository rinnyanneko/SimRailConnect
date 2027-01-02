# SimRailConnect.Mqtt Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把 SimRailConnect repo 的 `main` 從 MelonLoader mod 換成一個 net8.0 類別庫 `SimRailConnect.Mqtt`：連 SimRail 官方 MQTT，把各車型的 topic 統一成 `TrainState` 和 `SetTraction/SetBrake/EmergencyBrake` 等指令，車型差異全部放在 JSON 車型表。

**Architecture:** 純邏輯（解碼、catalog、車型表、狀態組裝、走行距離、手柄對應、控制仲裁、EB 解除程序）都是不碰網路的同步或可注入時間的類別，各自有單元測試；`SimRailMqttClient` 負責連線生命週期，透過 `IMqttTransport` 抽象連 MQTTnet，測試時換成 `FakeTransport` 並用實測錄檔重播。時間一律透過 `TimeProvider` 注入。

**Tech Stack:** .NET 8（`net8.0`）、C# 12、MQTTnet 4.3.7.1207、System.Text.Json、xUnit 2.9、Microsoft.Extensions.TimeProvider.Testing 8.x（只在測試）、GitHub Actions。

**Spec:** `docs/superpowers/specs/2026-12-11-simrail-mqtt-library-design.md`（以下稱「設計」，括號內為章節）

## Global Constraints

- 程式庫目標框架 `net8.0`；程式庫唯一的外部套件是 MQTTnet（設計 5.1）。測試專案可以用 xUnit 和 TimeProvider.Testing。
- 授權：新的 `main` 是 Apache 2.0，每個新的 `.cs` 檔開頭放 Apache 2.0 標頭：`// SPDX-License-Identifier: Apache-2.0` 加 `// Copyright (c) 2026 rinnyanneko`（設計 4）。
- Nullable 開啟、`TreatWarningsAsErrors` 開啟、file-scoped namespace，命名空間根是 `SimRailConnect.Mqtt`。
- Broker 預設 `127.0.0.1:1883`，MQTT 3.1.1，沒有驗證（設計 3）。
- 收到的訊息：`0x01` + 4 bytes little-endian float，或 `0x02` + UTF-8 字串；寫入：4 bytes little-endian float，**不加**型別 byte（設計 3）。
- `request_topics` 的 payload 是純文字 `all`，回應 topic 是 `request_topics_response`（設計 3）。
- 特殊值：`>= 3.0e38` 代表沒有目標；`32767` 代表不限速；號誌速度 `0` 代表停車（設計 3）。
- 未知一律是 `null`，絕不能用 0 代替（設計 2 反目標）。
- 只有呼叫端明確呼叫控制 API 才寫入；除了 `EmergencyBrakeAsync`，控制 API 都要先 `Engage()`（設計 5.2）。
- 程式庫不在遊戲行程內執行任何東西。
- 發佈來源：`https://code.mirukuneko.cc/api/packages/mirukuneko/nuget/index.json`，secret 名稱 `FORGEJO_NUGET_TOKEN`；沒有 secret 時只打包不推送（設計 5.1）。
- 舊 mod 保存：tag `legacy-melonloader-final` 和分支 `legacy-melonloader`，都指向 `744f04e`（設計 5.1）。

## Review Focus

1. **壞掉的 payload**：`0x01` 但長度不是 5、未知的型別 byte、NaN 或 Infinity、空 payload。預期：忽略、不丟例外、不寫進 store。→ Task 2 `Decode_RejectsMalformed`。
2. **catalog 的數字格式**：`"3.402823E+38"`、`""`、`"166.6667"` 在非英文語系（例如 `de-DE`）的機器上。預期：用 invariant culture 解析，空字串是 null。→ Task 3 `Parse_IsCultureInvariant`。
3. **EB 解除程序進行中斷線**：`holdUntil` 正按著按鈕時 broker 消失。預期：程序結束、不丟出未處理例外、EB 狀態回到 `Off`、之後重連不會再寫入那個按鈕。→ Task 10 `HoldUntil_TransportFailure_EndsWithoutThrow`、Task 12 `Disconnect_DuringRecovery_ResetsEmergency`。
4. **換車時還在 Engage，閉迴路正在跑**：預期：不會用舊車型的對照去寫新車的 topic；換車後 `IsEngaged == false`。→ Task 12 `VehicleChange_DropsEngagementWithoutWrites`。
5. **未知車型或車型表沒有速度 topic**：預期：`SpeedKmh == null`（不是 0），`SetTraction` 回傳 `Unsupported`，`EmergencyBrakeAsync` 回傳 `Unsupported`。→ Task 6 `Build_UnknownProfile_SpeedIsNull`、Task 9 `UnknownProfile_CommandsUnsupported`。

---

## File Structure

```text
SimRailConnect.sln
Directory.Build.props                         共用：net8.0、Nullable、TreatWarningsAsErrors、版本
LICENSE                                       Apache 2.0
README.md                                     改寫（Task 15）
.github/workflows/build.yml                   push/PR：build + test
.github/workflows/release.yml                 tag v*：pack + 有 secret 才推送
src/SimRailConnect.Mqtt/
  SimRailConnect.Mqtt.csproj
  SimRailMqttClient.cs                        生命週期、事件、組裝（Task 12）
  SimRailMqttOptions.cs
  Protocol/TopicValue.cs, PayloadCodec.cs     （Task 2）
  Protocol/Catalog.cs, CatalogParser.cs       （Task 3）
  State/Reading.cs, TopicStore.cs             （Task 4）
  Profiles/ProfileModel.cs, ProfileLoader.cs, ProfileValidator.cs, ProfileResolver.cs, ReadingKeys.cs （Task 5）
  Profiles/Data/general.json                  內嵌資源（Task 5）
  Profiles/Data/163.json, impuls.json         內嵌資源（Task 16）
  Profiles/profile.schema.json                編輯器用 JSON schema（Task 5）
  State/TrainState.cs, TrainStateBuilder.cs, SignalDecoder.cs （Task 6）
  Motion/DistanceTracker.cs, StopTargetTracker.cs （Task 7）
  Controls/RangeMapper.cs, PositionsMapper.cs, SteppedController.cs （Task 8）
  Controls/ControlArbiter.cs, ControlResult.cs, PendingWrite.cs （Task 9）
  Controls/EmergencyRecoveryRunner.cs, IInputWriter.cs （Task 10）
  Controls/TrainControls.cs                   公開的 client.Controls（Task 12）
  Transport/IMqttTransport.cs, MqttNetTransport.cs （Task 11）
src/SimRailConnect.Mqtt.Cli/                  即時檢視工具（Task 14）
tests/SimRailConnect.Mqtt.Tests/              每個類別一個 *Tests.cs；Fakes/FakeTransport.cs；Replay/JsonlReplay.cs
tests/fixtures/                               裁切過的實測 .jsonl（Task 1）
tools/mqtt-probe/                             Python 探測腳本（Task 1）
docs/manual-test-checklist.md                 實機測試清單（Task 16）
```

---

### Task 1: Repo 切換與專案骨架

**Files:**
- Delete: `src/SimRailConnect/**`、`SimRail.sln`、`WEBSOCKET_API.md`、`AGENTS.md`（舊 mod 的規則；新版在 Task 15 重寫）
- Create: `SimRailConnect.sln`、`Directory.Build.props`、`LICENSE`、`.gitignore`（加 `mqtt-dumps/`、`bin/`、`obj/`）、`.github/workflows/build.yml`、`src/SimRailConnect.Mqtt/SimRailConnect.Mqtt.csproj`、`tests/SimRailConnect.Mqtt.Tests/SimRailConnect.Mqtt.Tests.csproj`、`tests/SimRailConnect.Mqtt.Tests/SmokeTests.cs`
- Copy: `tools/mqtt-probe/*`（不含 `__pycache__`），來源是 `C:\Users\rinny\Nextcloud\Git\SimRailConnect\.claude\worktrees\simrailconnect-mqtt-necessity-3cab5b\tools\mqtt-probe\`
- Create: `tests/fixtures/cd163-session-start.jsonl`、`tests/fixtures/cd163-midsession.jsonl`、`tests/fixtures/impuls-midsession.jsonl`

**Interfaces:**
- Produces: 可建置的 solution；fixture 檔案格式（每行 JSON：`t` 秒數、`topic`、`kind`、`value`、`hex`；`kind == "text"` 是探測腳本自己送出的訊息，重播時要跳過）。

- [ ] **Step 1: 保存舊 mod。** 在 repo 根目錄執行 `git tag legacy-melonloader-final 744f04e` 和 `git branch legacy-melonloader 744f04e`。不要 push；推送留給使用者合併時決定。
- [ ] **Step 2: 刪除舊程式碼，建立 solution 和兩個專案。** 程式庫 csproj 參考 `MQTTnet` `4.3.7.1207`，設定 `PackageId=SimRailConnect.Mqtt`、`PackageLicenseExpression=Apache-2.0`、`GenerateDocumentationFile=true`，並把 `Profiles/Data/*.json` 設成 `EmbeddedResource`（`LogicalName` 用 `SimRailConnect.Mqtt.Profiles.%(Filename)%(Extension)`）。測試專案參考 xUnit 2.9.x、`xunit.runner.visualstudio`、`Microsoft.NET.Test.Sdk`、`Microsoft.Extensions.TimeProvider.Testing` 8.x，加 `InternalsVisibleTo("SimRailConnect.Mqtt.Tests")`。`Directory.Build.props` 設 `TargetFramework=net8.0`、`Nullable=enable`、`TreatWarningsAsErrors=true`、`LangVersion=12`、`Version=0.1.0`。
- [ ] **Step 3: 複製探測腳本，並裁切出三個 fixture。** 用一支一次性的 Python（放 scratchpad，不進 repo）從實測 worktree 的 `mqtt-dumps/` 產生：
  - `cd163-session-start.jsonl` ← `simrail-mqtt-20261211-202353.jsonl` 全部。
  - `cd163-midsession.jsonl` ← `simrail-mqtt-20261209-233605.jsonl`：第一筆 `request_topics_response`，加上 `t <= 60` 的所有其他行。
  - `impuls-midsession.jsonl` ← `simrail-mqtt-20261209-233011.jsonl`：第一筆 `request_topics_response`，加上 `100 <= t <= 130` 的所有其他行（車在這段開始動）。
  - 每個檔案要小於 1 MB。
- [ ] **Step 4: 寫 smoke test。** `SmokeTests.Assembly_Loads`：`Assert.Equal("SimRailConnect.Mqtt", typeof(SimRailConnect.Mqtt.SimRailMqttOptions).Assembly.GetName().Name)`。在 `src/SimRailConnect.Mqtt/SimRailMqttOptions.cs` 放一個空的 `public sealed class SimRailMqttOptions {}`，Task 12 再補欄位。
- [ ] **Step 5: 建立 `build.yml`。** 在 push 和 PR 時於 `ubuntu-latest` 跑 `dotnet restore`、`dotnet build -c Release --no-restore`、`dotnet test -c Release --no-build`。
- [ ] **Step 6: 驗證。** 執行 `dotnet build SimRailConnect.sln` 和 `dotnet test`，預期 build 成功，1 個測試 PASS。
- [ ] **Step 7: Commit。** `git add -A && git commit -m "replace MelonLoader mod with SimRailConnect.Mqtt scaffold"`

---

### Task 2: 訊息解碼（PayloadCodec）

**Files:**
- Create: `src/SimRailConnect.Mqtt/Protocol/TopicValue.cs`、`src/SimRailConnect.Mqtt/Protocol/PayloadCodec.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/PayloadCodecTests.cs`

**Interfaces:**
- Produces:
  - `public readonly record struct TopicValue(float? Number, string? Text)`：兩者剛好一個不是 null。
  - `public static class PayloadCodec`
    - `public static TopicValue? Decode(ReadOnlySpan<byte> payload)`
    - `public static byte[] EncodeFloat(float value)`

- [ ] **Step 1: 寫失敗的測試。**
  - `Decode_Float`：hex `010000f042` 解出 `Number == 120f`；hex `011573c23b` 解出約 `0.005934129f`（容許誤差 1e-9）。
  - `Decode_String`：hex `02313633` 解出 `Text == "163"`。
  - `Decode_RejectsMalformed`：以下全部回傳 null：`[]`、`[0x01]`、`[0x01,0,0,0]`、`[0x01,0,0,0,0,0]`、`[0x03,1,2]`、`0x01` 加上 `float.NaN` 的 bytes、`0x01` 加上 `float.PositiveInfinity` 的 bytes。
  - `EncodeFloat_IsRawLittleEndian`：`EncodeFloat(1f)` 等於 `{0x00,0x00,0x80,0x3F}`，長度 4，沒有型別 byte。
- [ ] **Step 2: 執行測試，確認失敗。** `dotnet test --filter FullyQualifiedName~PayloadCodecTests`，預期編譯失敗（類別不存在）。
- [ ] **Step 3: 實作。** 用 `BinaryPrimitives.ReadSingleLittleEndian` 和 `WriteSingleLittleEndian`，字串用 `Encoding.UTF8`。
- [ ] **Step 4: 執行測試，確認通過。** 同上指令，預期 PASS。
- [ ] **Step 5: Commit。** `git commit -am "add MQTT payload codec"`（新檔案要先 `git add`）

---

### Task 3: Catalog 解析

**Files:**
- Create: `src/SimRailConnect.Mqtt/Protocol/Catalog.cs`、`src/SimRailConnect.Mqtt/Protocol/CatalogParser.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/CatalogParserTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record CatalogEntry(string Topic, string Type, float? CurrentValue, string? RawValue)`
  - `public sealed record Catalog(IReadOnlyList<CatalogEntry> Inputs, IReadOnlyList<CatalogEntry> Outputs)`，另有 `bool HasInputs => Inputs.Count > 0`。
  - `public static class CatalogParser { public static Catalog? Parse(string json); }`：JSON 壞掉時回傳 null，不丟例外。

- [ ] **Step 1: 寫失敗的測試。**
  - `Parse_ReadsSections`：讀 `tests/fixtures/cd163-midsession.jsonl` 第一行的 `value`。預期 `Inputs.Count == 129`、`Outputs.Count == 80`，`trainset/braking_factor` 的 `CurrentValue` 約 `100.9009f`。
  - `Parse_EmptyValueIsNull`：`trainset/next_crossing_signal_distance` 的 `CurrentValue == null`，`RawValue == ""`。
  - `Parse_IsCultureInvariant`：把 `CultureInfo.CurrentCulture` 暫時設成 `de-DE` 解析同一份資料。預期 `trainset/next_distant_signal_distance` 約 `3.402823E+38f`，`braking_factor` 約 `100.9009f`。
  - `Parse_InvalidJsonReturnsNull`：`"{not json"` 回傳 null。
- [ ] **Step 2: 執行測試，確認失敗。** `dotnet test --filter FullyQualifiedName~CatalogParserTests`
- [ ] **Step 3: 實作。** 用 `System.Text.Json`，數字用 `float.TryParse(..., NumberStyles.Float, CultureInfo.InvariantCulture, ...)`；非數字的字串 `CurrentValue = null`，原字串保留在 `RawValue`。
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add request_topics catalog parser"`

---

### Task 4: Topic 儲存（Raw）

**Files:**
- Create: `src/SimRailConnect.Mqtt/State/Reading.cs`、`src/SimRailConnect.Mqtt/State/TopicStore.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/TopicStoreTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record Reading<T>(T Value, DateTimeOffset ReceivedAt)`
  - `public enum RawSource { Pushed, Catalog, Written }`
  - `public sealed record RawReading(TopicValue Value, DateTimeOffset ReceivedAt, RawSource Source)`
  - `public sealed class TopicStore`（執行緒安全）
    - `void SetPushed(string topic, TopicValue value, DateTimeOffset at)`
    - `void SetWritten(string topic, float value, DateTimeOffset at)`
    - `void MergeCatalog(Catalog catalog, DateTimeOffset at)`
    - `RawReading? Get(string topic)`
    - `float? GetNumber(string topic)`
    - `IReadOnlyDictionary<string, RawReading> Snapshot()`
    - `void Clear()`

**`MergeCatalog` 的規則：**
- 只採用 `trainset/*` 和 `physics_input_*` 的值。`etcs/*` 在 catalog 裡不可靠（設計 3），`physics_output_*` 本來就沒有值。
- 值為 null 的項目略過。
- 已經有 `Pushed` 或 `Written` 值的 topic 不覆蓋。

- [ ] **Step 1: 寫失敗的測試。**
  - `Pushed_ThenGet`：寫入後 `Get` 拿到相同的值和時間。
  - `MergeCatalog_SkipsEtcsAndNull`：catalog 裡有 `etcs/level`（`"0"`）、`trainset/mass`（`"110000"`）、`trainset/next_crossing_signal_distance`（`""`）。合併後只有 `trainset/mass` 有值，且 `Source == Catalog`。
  - `MergeCatalog_DoesNotOverridePushed`：先 push `trainset/next_signal_distance = 5`，再合併一份值是 `9` 的 catalog，結果仍然是 `5`。
  - `Clear_RemovesAll`。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~TopicStoreTests`
- [ ] **Step 3: 實作。** 用 `ConcurrentDictionary<string, RawReading>`。
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add thread-safe topic store"`

---

### Task 5: 車型表模型、載入、驗證與選擇

**Files:**
- Create: `src/SimRailConnect.Mqtt/Profiles/ProfileModel.cs`、`ReadingKeys.cs`、`ProfileLoader.cs`、`ProfileValidator.cs`、`ProfileResolver.cs`、`Profiles/Data/general.json`、`Profiles/profile.schema.json`
- Test: `tests/SimRailConnect.Mqtt.Tests/ProfileTests.cs`、`tests/SimRailConnect.Mqtt.Tests/TestProfiles/*.json`（只給測試用的假車型）

**Interfaces:**
- Produces（`namespace SimRailConnect.Mqtt.Profiles`；JSON 屬性名用 camelCase；多型用 `[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]`）：

```csharp
public sealed record VehicleProfile(
    string Id,
    IReadOnlyList<string> Designations,          // 對應 trainset/vehicle_designation
    IReadOnlyList<string> TopicPrefixes,         // 例如 "physics_input_163/"，用 catalog 判斷車型
    IReadOnlyDictionary<string, ReadingMap> Readings,   // key 用 ReadingKeys 常數
    IReadOnlyDictionary<string, HandleDef> Handles,     // key 是手柄 id
    CommandMap Commands);
public sealed record ReadingMap(string Topic, double Scale = 1, double Offset = 0, double? Resolution = null);
public sealed record HandleDef(string Topic, float RunningValue);
public sealed record CommandMap(
    IReadOnlyList<HandleSegment> Traction, IReadOnlyList<HandleSegment> Brake,
    EmergencyDef? Emergency, IReadOnlyList<RecoveryStep> EmergencyRecovery,
    DirectionMap? Direction, DoorsMap? Doors);
public sealed record HandleSegment(string Handle, double From, double To, HandleMapping Mapping);
// HandleMapping 子型別（kind）："range" | "positions" | "stepped"
public sealed record RangeMapping(IReadOnlyList<RangeSegment> Segments) : HandleMapping;
public sealed record RangeSegment(double InFrom, double InTo, float OutFrom, float OutTo);
public sealed record PositionsMapping(IReadOnlyList<PositionLevel> Positions, PositionRounding Rounding) : HandleMapping;
public sealed record PositionLevel(float Value, double Level);
public enum PositionRounding { AtLeast, Nearest }
public sealed record SteppedMapping(float Decrease, float Hold, float Increase,
    IReadOnlyList<FeedbackTerm> Feedback, double FeedbackMax, double Deadband) : HandleMapping;
public sealed record FeedbackTerm(string Topic, double Weight);
public sealed record EmergencyDef(string Handle, float Value);
// RecoveryStep 子型別（kind）："set" | "press" | "holdUntil" | "wait" | "waitUntil"
public sealed record SetStep(string Handle, float Value) : RecoveryStep;
public sealed record PressStep(string Topic, float Pressed, float Released, int HoldMs) : RecoveryStep;
public sealed record HoldUntilStep(string Topic, float Pressed, float Released, Condition Until, int TimeoutMs) : RecoveryStep;
public sealed record WaitStep(int Ms) : RecoveryStep;
public sealed record WaitUntilStep(Condition Until, int TimeoutMs) : RecoveryStep;
public sealed record Condition(string Topic, ConditionOp Op, float Value);
public enum ConditionOp { Eq, Gte, Lte }
public sealed record PressDef(string Topic, float Pressed, float Released, int HoldMs);
public sealed record DirectionMap(PressDef Forward, PressDef Neutral, PressDef Reverse);
public sealed record DoorsMap(PressDef? OpenLeft, PressDef? OpenRight, PressDef? Close);
public sealed record ResolvedProfile(VehicleProfile Effective, bool IsKnown);
public static class ProfileLoader {
    public static VehicleProfile LoadGeneral();                                    // 內嵌的 general.json
    public static IReadOnlyList<VehicleProfile> LoadVehicles(string? extraDirectory); // 內嵌 + 外部資料夾
    public static VehicleProfile Parse(string json, string sourceName);            // 驗證失敗丟 ProfileValidationException
}
public sealed class ProfileValidationException(string source, string path, string message) : Exception;
public sealed class ProfileResolver(VehicleProfile general, IReadOnlyList<VehicleProfile> vehicles) {
    public ResolvedProfile ResolveByDesignation(string designation);
    public ResolvedProfile? ResolveByCatalog(Catalog catalog);   // 沒有 input 時回傳 null（車還沒載入）
}
```

- **`ReadingKeys` 常數：** `Speed`、`Odometer`、`BrakeCylinder`、`BrakePipe`、`NextSignalDistance`、`NextSignalSpeed`、`NextSignalNextSpeed`、`NextSignalShuntingSpeed`、`NextDistantSignalDistance`、`BrakingFactor`、`Mass`、`Length`、`TimeHours`、`TimeMinutes`、`TimeSeconds`、`IsBotDriving`、`DirectionForward`、`DirectionNeutral`、`DirectionReverse`、`DoorLeftOpen`、`DoorRightOpen`、`ShpDisabled`、`CaDisabled`、`SifaDisabled`、`EtcsDisabled`、`ShpLamp`、`CaLamp`。字串值就是 camelCase 名稱，例如 `"speed"`。
- **固定 topic：** `VehicleDesignationTopic = "trainset/vehicle_designation"`、`TrainsetNameTopic = "trainset/name"`。
- **合併規則：** 車型表疊在 general 上。`Readings` 和 `Handles` 依 key 覆蓋。`Commands` 的每個屬性，只要車型表裡不是 null 或空清單，就整個取代 general 的。
- **`ResolveByCatalog` 的判斷：** 比對 catalog 的 Inputs 和 Outputs。第一個「有任何 topic 以它的某個 `TopicPrefixes` 開頭」的車型就是答案；都沒有的話，回傳 `IsKnown = false`，內容是 general。
- **`general.json` 內容：**
  - `readings`：
    - `trainset/*`：`next_signal_distance`、`next_signal_speed`、`next_signal_next_speed`、`next_signal_shunting_speed`、`next_distant_signal_distance`、`braking_factor`、`mass`、`length`、`is_bot_driving`
    - `physics_output_general/time_hours`、`time_minutes`、`time_seconds`
    - `physics_output_general/security_system_shp_disabled`、`security_system_ca_disabled`、`security_system_sifa_disabled`、`security_system_etcs_disabled`
    - 所有 `scale` 都是 1
  - `handles`、`commands`：空的
- **驗證規則**（失敗時丟例外，訊息要帶 JSON 路徑，例如 `commands.brake[1].mapping.segments`）：
  - `HandleSegment.Handle` 和 `EmergencyDef.Handle` 必須存在於 `Handles`。
  - 同一個指令的各個 segment：`From`/`To` 都在 [0,1] 之間，依序排列、不重疊，第一段從 0 開始，最後一段結束在 1。
  - `RangeMapping.Segments`：依序排列，第一段 `InFrom == 0`，最後一段 `InTo == 1`。
  - `PositionsMapping.Positions` 不能是空的。
  - `SteppedMapping`：`FeedbackMax > 0`、`Deadband >= 0`，`Feedback` 至少一項。
  - `TimeoutMs` 和 `HoldMs` 必須 > 0。
- **`profile.schema.json`：** JSON Schema draft 2020-12，跟上面的模型一致，給編輯器用。測試不需要驗證 schema。

- [ ] **Step 1: 寫失敗的測試。**
  - `LoadGeneral_HasSignalReadings`：`Readings["nextSignalDistance"].Topic == "trainset/next_signal_distance"`。
  - `Parse_ValidTestProfile`：讀 `TestProfiles/stepped-shared.json`（假車型：`main_brake` 是 `stepped`，`drive_handle` 同時被牽引和制動使用），解析成功，`Commands.Brake[0].Mapping is SteppedMapping`。
  - `Parse_UnknownHandleRef_Throws`：例外訊息包含 `commands.brake[0].handle`。
  - `Parse_SegmentGap_Throws`：指令的兩段是 [0,0.4] 和 [0.5,1] 時丟例外。
  - `Merge_VehicleOverridesGeneral`：假車型覆蓋 `speed` 後，`Effective.Readings["speed"]` 是車型的 topic，`nextSignalDistance` 仍是 general 的。
  - `ResolveByDesignation_UnknownIsGeneral`：`"xyz"` 得到 `IsKnown == false`。
  - `ResolveByCatalog_UsesPrefixes`：假車型 `TopicPrefixes = ["physics_input_163/"]`，用 `cd163-midsession` 的 catalog 能選出它。
  - `ResolveByCatalog_NoInputsReturnsNull`：用 `cd163-session-start` 第一筆 catalog（0 個 input）回傳 null。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~ProfileTests`
- [ ] **Step 3: 實作模型、載入器、驗證器、選擇器和 `general.json`、`profile.schema.json`。**
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add vehicle profile model, loader, validator and resolver"`

---

### Task 6: TrainState 組裝與號誌解碼

**Files:**
- Create: `src/SimRailConnect.Mqtt/State/TrainState.cs`、`TrainStateBuilder.cs`、`SignalDecoder.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/TrainStateBuilderTests.cs`、`SignalDecoderTests.cs`

**Interfaces:**
- Consumes: `TopicStore`（Task 4）、`ResolvedProfile`、`ReadingKeys`（Task 5）
- Produces（`namespace SimRailConnect.Mqtt`）：

```csharp
public enum ConnectionState { Disconnected, Connecting, Connected, Ready }
public enum DistanceSource { Odometer, IntegratedSpeed }
public enum TrainDirection { Forward, Neutral, Reverse }
public enum EmergencyBrakeState { Off, Active, Recovering, RecoveryFailed }
public sealed record SignalInfo(double DistanceMeters, double? SpeedKmh, bool IsStop, bool IsUnlimited,
    double? NextSpeedKmh, bool NextIsUnlimited, double? ShuntingSpeedKmh, DateTimeOffset ReceivedAt);
public sealed record DoorState(bool? LeftOpen, bool? RightOpen);
public sealed record SecurityState(bool? ShpDisabled, bool? CaDisabled, bool? SifaDisabled, bool? EtcsDisabled, bool? ShpLamp, bool? CaLamp);
public sealed record StopTargetState(double ArmedMeters, double RemainingMeters, DistanceSource Source);
public sealed record TrainState {
    ConnectionState Connection; string? VehicleDesignation; string? ProfileId; bool IsProfileKnown;
    Reading<bool>? IsBotDriving; Reading<double>? SpeedKmh; string? SpeedSource; double? SpeedResolution;
    Reading<double>? DistanceMeters; DistanceSource? DistanceSource; SignalInfo? NextSignal;
    Reading<double>? NextDistantSignalDistanceMeters; Reading<double>? BrakingFactor; Reading<double>? MassKg;
    Reading<double>? LengthMeters; Reading<TimeOnly>? GameTime; Reading<TrainDirection>? Direction;
    DoorState? Doors; Reading<double>? BrakeCylinderBar; Reading<double>? BrakePipeBar; SecurityState Security;
    EmergencyBrakeState Emergency; bool HasEmergencyRecovery; StopTargetState? StopTarget; bool IsEngaged;
    public static TrainState Disconnected { get; }   // 全部未知，Connection = Disconnected
}   // 全部用 init 屬性
public static class SignalDecoder {
    public static bool IsNoTarget(float v);          // v >= 3.0e38f
    public static SignalInfo? Decode(RawReading? distance, RawReading? speed, RawReading? nextSpeed, RawReading? shunting);
}
public static class TrainStateBuilder {
    public static TrainState Build(TopicStore store, ResolvedProfile? profile, string? designation,
        ConnectionState connection, TrainState carry);   // carry 帶入 Distance/StopTarget/Emergency/IsEngaged 等非 topic 欄位
}
```

- **數值換算：** `ReadingMap` 的值 = `raw * Scale + Offset`。
- **布林欄位：** 值 `>= 0.5` 為 true。
- **`GameTime`：** 三個時間 topic 都有值才組成，`ReceivedAt` 取三者中最新的。
- **`Direction`：** 三個燈號 topic 中值為 1 的那個；都沒有值則 null。
- **`SignalDecoder.Decode`：**
  - 距離沒有值或 `IsNoTarget` → null。
  - 速度 `32767` → `IsUnlimited = true`、`SpeedKmh = null`。
  - 速度 `0` → `IsStop = true`。
  - 速度沒有值 → `SpeedKmh = null`，兩個旗標都是 false。

- [ ] **Step 1: 寫失敗的測試。**
  - `SignalDecoder_NoTarget`：距離 `3.402823E+38f` → null。
  - `SignalDecoder_Unlimited`：距離 797、速度 32767、下一號誌 0 → `IsUnlimited`、`SpeedKmh == null`、`NextSpeedKmh == 0`、`NextIsUnlimited == false`。
  - `SignalDecoder_Stop`：速度 0 → `IsStop`。
  - `Build_AppliesScale`：假車型的 `speed` scale 3.6，store 裡值 10 → `SpeedKmh.Value == 36`，`SpeedSource` 是那個 topic。
  - `Build_UnknownProfile_SpeedIsNull`：`IsKnown == false` 而且 store 裡有 `physics_output_impuls/velocity` → `SpeedKmh == null`。
  - `Build_GameTimeNeedsAllThree`：只有時和分 → `GameTime == null`。
  - `Build_TimestampIsReceivedAt`：`BrakingFactor.ReceivedAt` 等於 store 寫入的時間。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter "FullyQualifiedName~TrainStateBuilderTests|FullyQualifiedName~SignalDecoderTests"`
- [ ] **Step 3: 實作。**
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add TrainState builder and signal decoding"`

---

### Task 7: 走行距離與停車目標

**Files:**
- Create: `src/SimRailConnect.Mqtt/Motion/DistanceTracker.cs`、`StopTargetTracker.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/MotionTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class DistanceTracker`
    - `DistanceTracker(bool hasOdometer)`
    - `void OnOdometer(double meters, DateTimeOffset at)`
    - `void OnSpeed(double kmh, DateTimeOffset at)`
    - `Reading<double>? GetDistance(DateTimeOffset now)`
    - `DistanceSource Source { get; }`
    - `void Reset()`
  - `public sealed class StopTargetTracker`
    - `void Arm(double meters, double distanceNow)`
    - `void Cancel()`
    - `StopTargetState? Get(double? distanceNow, DistanceSource source)`

**計算方式（計畫決定）：**
- **有 odometer：** 距離就是最新的 odometer 值（已經換算成公尺）。
- **沒有 odometer：** 用零階保持積分。遊戲只在速度改變時才推送，所以兩次推送之間速度視為不變。累計距離 = Σ 上一個速度 × 經過時間；`GetDistance(now)` 再加上「最後速度 × (now − 最後推送時間)」，這樣速度推送很稀疏的 CD163 也不會低估。第一筆速度之前回傳 null。
- **剩餘距離：** `ArmedMeters - (distanceNow - D0)`。不截在 0，衝過頭會變成負數，讓 TASC 能判斷過衝。`distanceNow` 是 null 時，`Get` 回傳 null。

- [ ] **Step 1: 寫失敗的測試。**
  - `Integrate_ZeroOrderHold`：t=0 時速度 36 km/h，t=10 s 時查詢，預期 100 m（誤差 1e-6）。t=10 時速度改成 0，t=20 時查詢，仍是 100 m。
  - `Integrate_NullBeforeFirstSpeed`。
  - `Odometer_UsesLatest`：`hasOdometer: true`，餵 5 和 12 → 12，`Source == Odometer`。
  - `StopTarget_CountsDown`：`Arm(350, 1000)`，距離到 1100 時剩 250；距離到 1400 時剩 -50。
  - `StopTarget_CancelClears`。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~MotionTests`
- [ ] **Step 3: 實作。**
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add distance tracking and stop target"`

---

### Task 8: 手柄對應（range、positions、stepped）

**Files:**
- Create: `src/SimRailConnect.Mqtt/Controls/RangeMapper.cs`、`PositionsMapper.cs`、`SteppedController.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/HandleMappingTests.cs`

**Interfaces:**
- Consumes: `RangeMapping`、`PositionsMapping`、`SteppedMapping`、`FeedbackTerm`（Task 5）
- Produces（皆為 `internal static`）：
  - `RangeMapper.Map(RangeMapping m, double level) -> float`
  - `PositionsMapper.Map(PositionsMapping m, double level) -> float`
  - `SteppedController.Feedback(SteppedMapping m, Func<string, float?> read) -> double?`：任一項沒有值就回傳 null，否則回傳 Σ weight × 值。
  - `SteppedController.Next(SteppedMapping m, double level, double? feedback) -> float`

**規則：**
- `level` 一律先截到 [0,1]。
- **`RangeMapper`：** 找到包含 `level` 的段做線性內插；落在兩段之間的空隙時，取上一段的起點（往制動多的方向取，計畫決定）。
- **`PositionsMapper`：**
  - `AtLeast`：取 `Level >= level` 中最小的；都沒有就取最大的。
  - `Nearest`：取最接近的，平手取較大的。
- **`SteppedController.Next`：** 目標 = `level * FeedbackMax`。
  - `feedback` 是 null → `Hold`。
  - `|目標 − feedback| <= Deadband` → `Hold`。
  - `feedback < 目標` → `Increase`。
  - 其他 → `Decrease`。

- [ ] **Step 1: 寫失敗的測試。**
  - `Range_ET22Style`：段為 [0,0]→[2,2] 和 [0.01,1]→[3.5,5.5]。`level 0` → 2；`1` → 5.5；`0.505` → 4.5；`0.005` → 3.5（空隙往上取）。
  - `Range_SharedNegative`：[0,1]→[0,-1.001]，`level 1` → -1.001。
  - `Range_ClampsInput`：`level 1.7` 等同 1，`-0.2` 等同 0。
  - `Positions_AtLeast`：位置 {1:0, 2:0.5, 3:1}。`0.3` → 2；`0.5` → 2；`0.51` → 3。
  - `Positions_Nearest`：同上清單，`0.3` → 2；`0.25` → 2（平手取大）。
  - `Stepped_Directions`：Decrease 3、Hold 4、Increase 5、FeedbackMax 4、Deadband 0.1。
    - `level 0.5`，feedback 1.0 → 5
    - feedback 2.05 → 4
    - feedback 3.0 → 3
    - feedback null → 4
  - `Stepped_FeedbackWeighted`：兩項 weight 1 和 0.5，值 2 和 2 → 3；其中一項沒有值 → null。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~HandleMappingTests`
- [ ] **Step 3: 實作。**
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add range, positions and stepped handle mapping"`

---

### Task 9: 控制仲裁（ControlArbiter）

**Files:**
- Create: `src/SimRailConnect.Mqtt/Controls/ControlArbiter.cs`、`ControlResult.cs`、`PendingWrite.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/ControlArbiterTests.cs`

**Interfaces:**
- Consumes: Task 5 模型、Task 8 的 mapper
- Produces：

```csharp
public enum ControlResult { Ok, NotEngaged, Unsupported, EmergencyActive, NotConnected }
internal readonly record struct PendingWrite(string Topic, float Value);
internal sealed class ControlArbiter {
    public ControlArbiter(VehicleProfile profile, Func<string, float?> read);
    public bool IsEngaged { get; }
    public EmergencyBrakeState Emergency { get; }
    public bool HasRecovery { get; }                       // profile.Commands.EmergencyRecovery 非空
    public ControlResult Engage();
    public (ControlResult, IReadOnlyList<PendingWrite>) Release();
    public ControlResult SetTraction(double level);        // NaN 丟 ArgumentOutOfRangeException
    public ControlResult SetBrake(double level);
    public (ControlResult, IReadOnlyList<PendingWrite>) EmergencyOn();
    public ControlResult BeginEmergencyRelease();           // Active → Recovering
    public IReadOnlyList<PendingWrite> CompleteEmergencyRelease(bool recovered); // 成功 → Off；失敗 → RecoveryFailed，回傳空
    public IReadOnlyList<PendingWrite> Compute();           // 每個控制週期呼叫，回傳每支手柄目前「想要」的值
    public (ControlResult, IReadOnlyList<PendingWrite>) Direction(TrainDirection d);   // 只回傳按下的值，按住和放開由 client 處理
    public (ControlResult, PressDef?) DoorPress(DoorSide side, bool open);
    public void Reset();                                    // 換車或斷線：不 Engage、EB Off、需求歸零，不產生寫入
}
public enum DoorSide { Left, Right }
```

**行為（依設計 5.2、5.3；標「計畫決定」的是設計沒寫到的）：**
- **`Compute`：**
  - 沒有 Engage → 回傳空，除非處於 EB 後的「自動緩解」模式。
  - 每支手柄：找出用到它的 segment，`segmentLevel = clamp((demand − From)/(To − From), 0, 1)`。
  - **共用手柄：** 這支手柄同時有牽引和制動的 segment 時，制動 `segmentLevel > 0` 就用制動的 mapping，否則用牽引的 mapping。
  - **EB 期間：** `Active` 或 `Recovering` 時回傳空。
- **`EmergencyOn`：**
  - 不需要 Engage。
  - 回傳 EB 那支手柄寫 EB 值。
  - **切斷牽引**（計畫決定）：每支有牽引 segment、而且**不是 EB 手柄**的手柄，寫入它的 `HandleDef.RunningValue`（空檔或運轉位置）。共用手柄也包括在內。不使用 mapping 算出的「牽引 level 0」值，理由如下：
    - Impuls 2：`drive_handle` 是牽引和制動共用，EB 在 `main_brake`。如果因為共用就跳過，EB 期間會保留 ATO 原本的牽引值；所以要寫 `RunningValue` 0（空檔）。
    - Elf：EB 就在 `drive_handle` 0，它本身就是 EB 手柄，所以跳過。手柄放在 EB 位置已經不會有牽引，再寫牽引值反而會把 EB 蓋掉。
    - Traxx：牽引是 `stepped`。EB 期間閉迴路停止，寫一次「遞減」不保證會停在 0，所以直接寫 `RunningValue` 3（空檔）。
  - 狀態變成 `Active`。
  - 車型表沒有 `Emergency` → `Unsupported`。
- **`CompleteEmergencyRelease(true)`：**
  - 狀態變成 `Off`。
  - 如果 Engage 中：下一次 `Compute` 照最新需求寫入，回傳空。
  - 如果沒有 Engage：`range`/`positions` 的制動手柄回傳 `RunningValue`；`stepped` 進入「自動緩解」模式，`Compute` 以 level 0 驅動，直到回饋 `<= Deadband` 時寫一次 `Hold`，然後離開這個模式。
  - 沒有解除程序時，client 直接呼叫 `CompleteEmergencyRelease(true)`。
- **`Release`：**
  - 牽引手柄寫 level 0 的值。
  - `stepped` 制動寫 `Hold`。
  - `range`/`positions` 制動不寫。
  - 之後 `IsEngaged = false`。
  - EB 中呼叫 `Release` 只會把 `IsEngaged` 設成 false，不產生寫入。
- **其他：**
  - 沒有對應 segment 的指令回傳 `Unsupported`。
  - 沒有 Engage 時呼叫 `SetTraction`、`SetBrake`、`Direction`、`DoorPress` → `NotEngaged`。
  - EB 期間呼叫 `SetTraction`、`SetBrake` → 記下需求並回傳 `EmergencyActive`。

- [ ] **Step 1: 寫失敗的測試。** 用 `TestProfiles/stepped-shared.json`，再加一份 `TestProfiles/multi-range.json`（`SetBrake` 是 `ed`（range，[0,0.3]）接 `main`（range，[0.3,1]）兩段）。
  - `NotEngaged_RejectsAndWritesNothing`
  - `UnknownProfile_CommandsUnsupported`：用 general 建立的 arbiter，`Engage` 後 `SetTraction` → `Unsupported`；`EmergencyOn` → `Unsupported`。
  - `SharedHandle_BrakeWins`：牽引 0.8、制動 0.2，`drive_handle` 的值等於制動 mapping 在 level 0.2 的結果。制動改回 0 後，等於牽引 0.8 的結果。
  - `MultiSegment_Sequential`：制動 0.15 → `ed` 在 0.5、`main` 在 0；制動 0.65 → `ed` 在 1、`main` 在 0.5。
  - `Emergency_LocksHandle`：`EmergencyOn` 寫入 EB 值，之後 `Compute` 是空的；`SetBrake` 回傳 `EmergencyActive`。
  - `Emergency_CutsTraction_SharedHandle`：stepped-shared 車型（EB 在 `main_brake`，`drive_handle` 共用）。先設牽引 0.8，`EmergencyOn` 的寫入要同時包含 `main_brake` = EB 值，以及 `drive_handle` = 它的 `RunningValue`。
  - `Emergency_DoesNotOverwriteEbHandle`：新增 `TestProfiles/single-lever.json`，模仿 Elf：EB 是 `drive_handle` 的 0，牽引和制動也都用 `drive_handle`。`EmergencyOn` 只能寫一次 `drive_handle` = 0，不能有其他 `drive_handle` 寫入。
  - `Emergency_SteppedTraction_WritesNeutral`：牽引是 `stepped` 的假車型，`EmergencyOn` 寫入的是牽引手柄的 `RunningValue`，不是 `Decrease`。
  - `Emergency_ReleaseEngaged_ResumesDemand`：完成解除後，`Compute` 照 EB 期間記下的需求寫入。
  - `Emergency_ReleaseNotEngaged_SteppedAutoRelease`：回饋 2.0 時 `Compute` 回傳 Decrease；回饋 0.05 時回傳 Hold；之後 `Compute` 是空的。
  - `Emergency_RecoveryFailed`：`CompleteEmergencyRelease(false)` 後狀態是 `RecoveryFailed`，`Compute` 仍然是空的。
  - `Release_HoldsBrake`：stepped 制動寫 Hold，牽引寫 level 0 的值，range 制動不寫。
  - `SetBrake_NaN_Throws`
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~ControlArbiterTests`
- [ ] **Step 3: 實作。** 內部用一把 `lock`。
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add control arbiter with shared handles and EB latch"`

---

### Task 10: EB 解除程序執行器

**Files:**
- Create: `src/SimRailConnect.Mqtt/Controls/IInputWriter.cs`、`EmergencyRecoveryRunner.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/EmergencyRecoveryRunnerTests.cs`

**Interfaces:**
- Consumes: `RecoveryStep` 子型別、`Condition`、`HandleDef`（Task 5）
- Produces:
  - `internal interface IInputWriter { Task WriteAsync(string topic, float value, CancellationToken ct); }`
  - `internal sealed class EmergencyRecoveryRunner(TimeProvider time, Func<string, float?> read, IInputWriter writer, IReadOnlyDictionary<string, HandleDef> handles)`
    - `Task<bool> RunAsync(IReadOnlyList<RecoveryStep> steps, CancellationToken ct)`

**規則：**
- 依序執行，任何逾時就回傳 false。
- 等待條件時，每 50 ms 檢查一次。
- 條件的 topic 沒有值 → 視為不成立。
- `HoldUntilStep` 一定在 `finally` 裡寫回 `Released`。如果這次寫入也失敗，吞掉例外。
- `WriteAsync` 丟出例外 → 回傳 false。
- `ct` 被取消 → 回傳 false，不丟例外。

- [ ] **Step 1: 寫失敗的測試。** 用 `FakeTimeProvider`、記錄寫入的假 writer，以及可以由測試改值的字典當 `read`。
  - `Set_WritesHandleTopic`
  - `Press_WritesPressedThenReleasedAfterHold`：按住 500 ms，先寫 1，時間前進 500 ms 後寫 0。
  - `HoldUntil_ReleasesWhenConditionMet`：按住 `unlock_brake_pipe`，直到 `brakepipelocked == 0`。前 2 秒值是 1，之後改成 0 → 回傳 true，寫入順序是 1 然後 0。
  - `HoldUntil_TimeoutReleasesAndFails`：條件一直不成立，3000 ms 逾時 → 回傳 false，最後一次寫入是 0。
  - `WaitUntil_MissingTopicTimesOut`
  - `HoldUntil_TransportFailure_EndsWithoutThrow`：第二次寫入丟 `InvalidOperationException` → 回傳 false，不丟例外。
  - `Cancelled_ReturnsFalse`
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~EmergencyRecoveryRunnerTests`
- [ ] **Step 3: 實作。** 等待用 `Task.Delay(TimeSpan, time, ct)`。
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add EB recovery sequence runner"`

---

### Task 11: 傳輸層

**Files:**
- Create: `src/SimRailConnect.Mqtt/Transport/IMqttTransport.cs`、`MqttNetTransport.cs`
- Create (test): `tests/SimRailConnect.Mqtt.Tests/Fakes/FakeTransport.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/FakeTransportTests.cs`

**Interfaces:**
- Produces:

```csharp
public interface IMqttTransport : IAsyncDisposable {
    event Func<string, ReadOnlyMemory<byte>, Task>? MessageReceived;
    event Func<Task>? Disconnected;
    bool IsConnected { get; }
    Task<bool> TryConnectAsync(string host, int port, string clientId, CancellationToken ct); // 連不上回傳 false，不丟例外
    Task SubscribeAsync(string filter, CancellationToken ct);
    Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
}
```

- **`MqttNetTransport`：** 用 MQTTnet 4.3.7.1207。設定 `MqttProtocolVersion.V311`、`WithCleanSession(false)`（讓 broker 能依 Client ID 補送，設計 3）、`WithKeepAlivePeriod(5 s)`、連線逾時 2 s。publish 用 QoS 0，訂閱用 QoS 1。
- **`FakeTransport`（只在測試）：**
  - `Connectable`：控制下一次連線成不成功。
  - `Published`：記錄送出的 `(topic, bytes)`。
  - `Task DeliverAsync(string topic, byte[] payload)`：模擬收到訊息。
  - `Task DropAsync()`：觸發 `Disconnected`，並把 `IsConnected` 設成 false。
  - `Func<string, ReadOnlyMemory<byte>, byte[]?>? AutoReply`：收到 publish 時要回覆的內容，用來在收到 `request_topics` 時回 catalog。
  - `FailPublish`：設成 true 時，`PublishAsync` 丟例外。

- [ ] **Step 1: 寫失敗的測試。** 驗證 fake 本身的行為：
  - `Fake_DeliverRaisesEvent`
  - `Fake_AutoReplyOnPublish`
  - `Fake_DropRaisesDisconnected`
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~FakeTransportTests`
- [ ] **Step 3: 實作介面、`MqttNetTransport` 和 `FakeTransport`。** `MqttNetTransport` 不寫單元測試，在 Task 14、16 實機驗證。
- [ ] **Step 4: 執行測試，確認通過，並 `dotnet build`。**
- [ ] **Step 5: Commit。** `git commit -m "add MQTT transport abstraction and MQTTnet implementation"`

---

### Task 12: SimRailMqttClient（生命週期、Controls、StopTarget、Raw）

**Files:**
- Modify: `src/SimRailConnect.Mqtt/SimRailMqttOptions.cs`
- Create: `src/SimRailConnect.Mqtt/SimRailMqttClient.cs`、`src/SimRailConnect.Mqtt/Controls/TrainControls.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/SimRailMqttClientTests.cs`

**Interfaces:**
- Consumes: Task 2–11 的全部類別
- Produces（公開 API，對應設計 5.2）：

```csharp
public sealed class SimRailMqttOptions {
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 1883;
    public string ClientId { get; init; } = "simrailconnect-mqtt";
    public TimeSpan ReconnectInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan CatalogRetryInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan ControlInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public string? ProfileDirectory { get; init; }
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
public sealed class SimRailMqttClient : IAsyncDisposable {
    public SimRailMqttClient(SimRailMqttOptions options);
    internal SimRailMqttClient(SimRailMqttOptions options, IMqttTransport transport);
    public TrainState Current { get; }
    public event EventHandler<TrainState>? StateChanged;
    public event EventHandler<ConnectionState>? ConnectionChanged;
    public TrainControls Controls { get; }
    public StopTargetControl StopTarget { get; }
    public RawAccess Raw { get; }
    public Task StartAsync(CancellationToken ct);
    public Task StopAsync();
}
public sealed class TrainControls {
    public ControlResult Engage();
    public Task<ControlResult> ReleaseAsync();
    public Task<ControlResult> SetTractionAsync(double level);
    public Task<ControlResult> SetBrakeAsync(double level);
    public Task<ControlResult> EmergencyBrakeAsync(bool active);
    public Task<ControlResult> SetDirectionAsync(TrainDirection direction);
    public Task<ControlResult> SetDoorsAsync(DoorSide side, bool open);
}
public sealed class StopTargetControl { public void Arm(double distanceMeters); public void Cancel(); }
public sealed class RawAccess {
    public float? Get(string topic);
    public RawReading? GetReading(string topic);
    public IReadOnlyDictionary<string, RawReading> Snapshot();
}
```

**行為（設計 5.4、5.6、5.7）：**
- **連線迴圈：**
  - 每 `ReconnectInterval` 嘗試一次 `TryConnectAsync`。連上後訂閱 `#`、`Connection = Connected`，並立刻 publish `request_topics`（payload `all`）。
- **收到 `request_topics_response`：**
  - 解析 catalog，`MergeCatalog`。
  - 沒有 input → 等 `CatalogRetryInterval` 後重查。
  - 有 input 而且還沒選定車型 → `ResolveByCatalog`。
  - 選定車型而且拿到有 input 的 catalog → `Connection = Ready`。
- **收到 `trainset/vehicle_designation`：**
  - 跟目前不同時：如果原本已選定車型，視為換車（見下）。
  - 接著 `ResolveByDesignation`，並再查一次 catalog。
- **收到 `trainset/name`：** 跟之前記錄的不同（而且之前有記錄）時，也視為換車。
- **換車：**
  - `arbiter.Reset()`，不寫入。
  - 清空 store 裡 `physics_*` 的值。
  - 重設 `DistanceTracker`，取消 `StopTarget`。
  - 用新的車型表重建 arbiter。
  - 回到 `Connected`，等新的 catalog。
- **斷線：**
  - 取消進行中的 EB 解除程序。
  - `store.Clear()`、`arbiter.Reset()`、重設距離和停車目標。
  - `Current = TrainState.Disconnected`，Emergency 回到 `Off`。
  - 觸發 `ConnectionChanged`。
- **每收到一則訊息：**
  - 解碼後 `SetPushed`。
  - 是速度或 odometer 的 topic 就餵給 `DistanceTracker`（套用 scale）。
  - 重建 `TrainState`，用 `Interlocked.Exchange` 換上新的，再觸發 `StateChanged`。
- **控制週期：** 每 `ControlInterval` 用 `PeriodicTimer(interval, TimeProvider)`：
  - 呼叫 `arbiter.Compute()`。
  - 只有值跟 store 裡該 topic 最後的 `Written` 值不同時才 publish。publish 後 `SetWritten`。
- **`EmergencyBrakeAsync(false)`：**
  - `BeginEmergencyRelease`。
  - 有解除程序 → 在背景執行 `EmergencyRecoveryRunner`，完成後呼叫 `CompleteEmergencyRelease(result)`。
  - 沒有解除程序 → 寫 EB 手柄的 `RunningValue`，再呼叫 `CompleteEmergencyRelease(true)`。
- **方向和門：** 用 `PressDef` 寫按下值，等 `HoldMs` 後寫放開值。
- **其他：**
  - 沒連線時，控制 API 回傳 `NotConnected`。
  - `DisposeAsync`：連線中而且 Engage 時，先執行 `ReleaseAsync`，再停止迴圈、斷線。
  - 事件 handler 丟出的例外要吞掉，不能弄死迴圈。

- [ ] **Step 1: 寫失敗的測試。** 用 `FakeTransport`、`FakeTimeProvider`，以及 `ProfileDirectory` 指向 `TestProfiles/`。
  - `Connects_SubscribesAndRequestsCatalog`：`Published` 包含 `request_topics` = `all`。
  - `CatalogWithoutInputs_Retries`：前兩次回覆 0 個 input，時間前進 2 s 後有第二次 publish。
  - `Ready_AfterDesignationAndCatalog`
  - `Ready_ByCatalogPrefix_WithoutDesignation`
  - `Disconnect_ClearsToUnknown`：斷線後 `Current.SpeedKmh == null`、`Connection == Disconnected`。
  - `ControlLoop_PublishesOnlyChanges`：Engage、`SetBrake(0.5)`（range），前進 3 個週期 → 該 topic 只 publish 一次，而且 payload 是 4 bytes。
  - `VehicleChange_DropsEngagementWithoutWrites`：Engage、`SetTraction(0.5)`，送入不同的 designation → `Current.IsEngaged == false`，之後的週期不寫入任何 topic。
  - `Emergency_RunsRecovery`：stepped-shared 車型的 `holdUntil` 解除程序。`EmergencyBrakeAsync(true)` → EB 寫入；`EmergencyBrakeAsync(false)` → 狀態 `Recovering`；deliver 條件 topic 的值為 0 → 狀態 `Off`。
  - `Disconnect_DuringRecovery_ResetsEmergency`：Recovering 中 `DropAsync` → `Emergency == Off`，沒有未處理的例外；`Connectable = true` 重連後，`Published` 不再出現那個按鈕 topic。
  - `Dispose_ReleasesWhenEngaged`
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~SimRailMqttClientTests`
- [ ] **Step 3: 實作。** 狀態變更都在一把 `lock` 裡做；publish 和事件觸發在 lock 外。
- [ ] **Step 4: 執行測試，確認通過。** 再跑一次全部測試，`dotnet test`。
- [ ] **Step 5: Commit。** `git commit -m "add SimRailMqttClient lifecycle, controls and stop target"`

---

### Task 13: 實測錄檔重播測試

**Files:**
- Create: `tests/SimRailConnect.Mqtt.Tests/Replay/JsonlReplay.cs`、`tests/SimRailConnect.Mqtt.Tests/ReplayTests.cs`
- Create: `tests/SimRailConnect.Mqtt.Tests/TestProfiles/replay-163.json`（暫時的：`designations ["163"]`、`topicPrefixes ["physics_input_163/","physics_output_163/"]`、`speed` → `physics_output_163/speedometer` scale 1。Task 16 會換成正式的車型表。）

**Interfaces:**
- Consumes: `FakeTransport`（Task 11）、`SimRailMqttClient`（Task 12）
- Produces:
  - `static class JsonlReplay`
    - `static IReadOnlyList<(double T, string Topic, byte[] Payload)> Load(string path)`：跳過 `kind == "text"`，用 `hex` 欄位還原 bytes。
    - `static Task PlayAsync(FakeTransport t, FakeTimeProvider time, IReadOnlyList<...> msgs)`：照 `T` 的差距推進時間再 deliver。

**FakeTransport 的設定：** `AutoReply` 收到 `request_topics` 時，回覆錄檔裡「目前播放時間點以前」的最後一筆 `request_topics_response`。

- [ ] **Step 1: 寫失敗的測試。**
  - `Cd163SessionStart_BecomesReadyWithFullState`：
    - 播完後 `VehicleDesignation == "163"`、`IsProfileKnown`。
    - `SpeedKmh.Value == 120`。
    - `NextSignal` 不是 null。
    - `Security.ShpDisabled` 不是 null。
    - 因為錄檔在開場推送之後還有一筆有 input 的 catalog，所以 `Connection == Ready`。如果實際錄檔做不到，改成斷言 `Connected`，並在測試註解說明原因。
  - `Cd163Midsession_ResolvesByPrefix`：
    - `VehicleDesignation == null`、`ProfileId == "replay-163"`、`Connection == Ready`。
    - `BrakingFactor.Value` 約 100.9009。
    - 停車目標 `Arm(500)` 後播放 30 秒，`RemainingMeters < 500`，`DistanceSource == IntegratedSpeed`。
  - `ImpulsMidsession_UnknownVehicleKeepsSpeedNull`：沒有 Impuls 車型表時，`IsProfileKnown == false`、`SpeedKmh == null`，但 `NextSignal` 和 `MassKg`（110000）有值。
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~ReplayTests`
- [ ] **Step 3: 實作 `JsonlReplay`，必要時修正 client 的 bug。** 修 bug 要附上對應的單元測試。
- [ ] **Step 4: 執行測試，確認通過。**
- [ ] **Step 5: Commit。** `git commit -m "add replay tests from recorded sessions"`

---

### Task 14: 即時檢視 CLI

**Files:**
- Create: `src/SimRailConnect.Mqtt.Cli/SimRailConnect.Mqtt.Cli.csproj`（`OutputType Exe`，`PackAsTool true`，`ToolCommandName srmqtt`）、`Program.cs`、`StateFormatter.cs`
- Test: `tests/SimRailConnect.Mqtt.Tests/StateFormatterTests.cs`（測試專案參考 CLI 專案）

**Interfaces:**
- Consumes: `SimRailMqttClient`、`TrainState`、`RawAccess`
- Produces:
  - `srmqtt [--host 127.0.0.1] [--port 1883] [--profiles <dir>] [--unmapped]`
  - `internal static class StateFormatter`
    - `static string Format(TrainState s)`：每個欄位一行，格式是 `名稱: 值 (來源 topic, 收到時間)`；未知顯示 `—`。
    - `static IReadOnlyList<string> Unmapped(IReadOnlyDictionary<string, RawReading> raw, VehicleProfile profile)`：有收到但車型表沒用到的 topic，排序後回傳。

**行為：**
- 每 250 ms 清畫面重繪。
- `--unmapped` 時，在下方列出沒對照到的 topic 和最新值。
- Ctrl+C 結束時呼叫 `DisposeAsync`。
- CLI 不提供任何寫入功能。寫入測試用 `tools/mqtt-probe/simrail_mqtt_write_test.py`。

- [ ] **Step 1: 寫失敗的測試。**
  - `Format_UnknownShowsDash`
  - `Format_ShowsSourceTopic`
  - `Unmapped_ExcludesProfileTopics`
- [ ] **Step 2: 執行測試，確認失敗。** `--filter FullyQualifiedName~StateFormatterTests`
- [ ] **Step 3: 實作。**
- [ ] **Step 4: 執行測試，確認通過，並 `dotnet run --project src/SimRailConnect.Mqtt.Cli -- --help`。** 預期印出用法。
- [ ] **Step 5: Commit。** `git commit -m "add srmqtt live view CLI"`

---

### Task 15: 打包、發佈流程與文件

**Files:**
- Create: `.github/workflows/release.yml`、`AGENTS.md`（新版）、`docs/profiles.md`
- Modify: `README.md`（整份重寫）、`src/SimRailConnect.Mqtt/SimRailConnect.Mqtt.csproj`（套件中繼資料）

**`release.yml`：**
- 在 push tag `v*` 時觸發。
- `dotnet test`，再用 `dotnet pack -c Release -p:Version=${GITHUB_REF_NAME#v}` 打包程式庫和 CLI，並上傳成 artifact。
- 只有在 `secrets.FORGEJO_NUGET_TOKEN` 不是空的時候才執行推送：
  - `dotnet nuget push "**/*.nupkg" --source https://code.mirukuneko.cc/api/packages/mirukuneko/nuget/index.json --api-key ${{ secrets.FORGEJO_NUGET_TOKEN }}`
- 用 `if: ${{ secrets.FORGEJO_NUGET_TOKEN != '' }}` 的模式時，要先把 secret 放進 env 再判斷。

**README 必須包含：**
1. 這是什麼、為什麼取代舊 mod，包含已知的崩潰情境（設計 1）。
2. 舊版在哪裡：分支 `legacy-melonloader`、tag `legacy-melonloader-final`，授權 GPLv3。
3. 遊戲設定：Options → Controls → External input，改了要重開 session。
4. 安裝方式：`nuget.config` 範例，加上 Forgejo 來源。
5. API 範例：設計 5.2 的程式碼。
6. 執行緒注意事項：事件在背景執行緒觸發，Godot 要用 `CallDeferred`。
7. 支援的車型表，以及如何新增（連到 `docs/profiles.md`）。
8. 授權 Apache 2.0。

**`docs/profiles.md`：**
- JSON 格式說明，以及四種驅動方式。
- EB 解除程序的五種步驟。
- 新增車型的流程：`srmqtt --unmapped`，再用 `tools/mqtt-probe`。

**`AGENTS.md`：** 新專案的建置和測試指令、Global Constraints 的重點、「不得在遊戲行程內執行」、「車型差異只能放在 JSON」。

- [ ] **Step 1: 寫 `release.yml`。** 用 `act` 或 GitHub 線上的 workflow 語法檢查都可以；本機至少跑一次 `dotnet pack -c Release -p:Version=0.1.0`，確認產出兩個 `.nupkg`。
- [ ] **Step 2: 寫 README、`docs/profiles.md`、`AGENTS.md`。**
- [ ] **Step 3: 驗證 README 的 API 範例。** 在測試專案加一個 `ReadmeSampleTests.Sample_Compiles`，內容照抄 README 的範例程式（只要能編譯、用 FakeTransport 跑過）。執行 `dotnet test`，預期 PASS。
- [ ] **Step 4: Commit。** `git commit -m "add release workflow and documentation"`

---

### Task 16: 實機測量、正式車型表（Impuls、CD163）與實機測試清單

這個任務需要使用者在遊戲裡操作。實作者先準備好清單和指令，再請使用者跑，拿到結果後寫車型表。

**Files:**
- Create: `docs/manual-test-checklist.md`、`src/SimRailConnect.Mqtt/Profiles/Data/163.json`、`src/SimRailConnect.Mqtt/Profiles/Data/impuls.json`
- Create: `tests/fixtures/impuls-session-start.jsonl`、`tests/fixtures/vehicle-change.jsonl`、`tests/fixtures/reconnect.jsonl`（設計 5.9 缺的三種錄檔）
- Test: `tests/SimRailConnect.Mqtt.Tests/BundledProfileTests.cs`、`ReplayTests.cs` 加上 Impuls 的測試

**`manual-test-checklist.md` 內容：**
- 設計第 7 節的 9 個問題，每題寫成「操作步驟 → 要用哪個指令錄 → 要看哪個值」。
- 指令用：
  - `tools/mqtt-probe/simrail_mqtt_probe.py --wait --duration 20 --raw-log`（開場）
  - `--duration 120 --repeat 1 --raw-log`（行駛）
  - `simrail_mqtt_write_test.py --test ...`（寫入）
- 另外加三段錄檔流程：Impuls 開場、session 中換車、斷線重連（回主選單再進入）。
- 最後是「v1 實機驗收」：用 `srmqtt` 確認兩種車型的速度、號誌、時間正確；寫一支 3 行的 `samples/` 小程式，或用測試主控台呼叫 `SetTraction`、`SetBrake`、`EmergencyBrakeAsync(true/false)`，確認車真的有反應、EB 解除程序能完成。

**步驟：**
- [ ] **Step 1: 寫 `manual-test-checklist.md`，交給使用者執行。** 等使用者把錄檔和結果交回來。**沒有結果之前不要寫車型表。**
- [ ] **Step 2: 依結果寫 `163.json` 和 `impuls.json`。** 每個值旁邊的 `"$comment"` 要註明來源（實測日期或 wiki）。最低要求是速度、牽引、常用制動、EB（設計 5.3）；門和方向沒測到的就不寫。`impuls.json` 的 `designations` 用實測到的值，`topicPrefixes` 用 `["physics_input_impuls/","physics_output_impuls/"]`。
- [ ] **Step 3: 寫失敗的測試。**
  - `BundledProfiles_AllValidate`：所有內嵌的車型表都能載入。
  - `Bundled163_HasMinimumCommands`、`BundledImpuls_HasMinimumCommands`：`Readings` 有 `speed`；`Commands.Traction`、`Commands.Brake` 非空；`Emergency` 不是 null。
  - `ImpulsSessionStart_Ready`：用新錄檔，斷言 `IsProfileKnown`，而且 `SpeedKmh` 跟錄檔裡的值經過 scale 換算後相同。
  - `VehicleChange_Replay_SwitchesProfile`、`Reconnect_Replay_ReturnsToReady`。
  - 把 Task 13 的 `replay-163.json` 換成內嵌的 `163.json`，刪掉暫時的檔案。
- [ ] **Step 4: 執行測試，確認失敗後實作或修正，再確認通過。** `dotnet test`
- [ ] **Step 5: 請使用者跑「v1 實機驗收」，記錄結果到 checklist。**
- [ ] **Step 6: Commit。** `git commit -m "add measured Impuls and CD163 profiles"`
