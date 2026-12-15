// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Models.Ai;
using MIWIHomeDeck.Services.Ai;

namespace MIWIHomeDeck.Services;

/// <summary>
/// 「新建场景 / 新建自动化」创建链路探针。
/// 完全复刻 MainViewModel.SaveSceneEditorAsync 的行为：
/// SceneDraftFactory.CreateBlank → 塞一条设备动作（自动化再加一条定时触发）→ SaveSceneAsync。
/// 目的：云端到底回了什么错（还是根本成功，说明问题在 UI 层）。
///
/// 用法：MIWIHomeDeck.exe --create-probe
/// 输出：%APPDATA%\Feiyu\MIWIHomeDeck\create-probe\summary.txt（成功创建的测试对象会立即删除）
/// </summary>
internal static class CreateProbe
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly StringBuilder Sb = new();
    private static string _dir = "";

    private static void W(string s)
    {
        Console.WriteLine(s);
        Sb.AppendLine(s);
    }

    public static async Task RunAsync()
    {
        _dir = Path.Combine(AppPaths.Dir, "create-probe");
        Directory.CreateDirectory(_dir);
        Sb.Clear();

        W($"MIWIHomeDeck 创建链路探针  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        W("原则：只新建 enable=false 的测试对象，成功后立即删除；不改任何现有对象。");
        W("");

        var auth = MijiaAuth.LoadOrEmpty();
        if (string.IsNullOrEmpty(auth.Auth.ServiceToken)) { W("!! 没有登录态"); await FinishAsync(); return; }
        if (!auth.HasValidAuth() && !await auth.RefreshServiceTokenAsync())
        { W($"!! 续期失败：{auth.LastRefreshError ?? "未知"}"); await FinishAsync(); return; }
        var client = new MijiaClient(auth);

        var homes = await client.GetHomesAsync(forceRefresh: true);
        var home = homes.FirstOrDefault();
        if (home == null) { W("!! 没有家庭"); await FinishAsync(); return; }
        W($"家庭：{home.Name} id={home.Id}");

        var devices = await client.GetAllDevicesAsync();
        var dev = devices.FirstOrDefault(d => !string.IsNullOrEmpty(d.Did));
        if (dev == null) { W("!! 没有设备"); await FinishAsync(); return; }
        W($"测试设备：{dev.Name} did={dev.Did} model={dev.Model}");
        W("");

        var stamp = DateTime.Now.ToString("HHmmss");

        // ===== 修复后全链路：工厂默认值直接提交 =====
        await CaseAsync(client, home, stamp, 1, "场景-工厂默认", automation: false, dev);
        await CaseAsync(client, home, stamp, 2, "自动化-工厂默认", automation: true, dev);
        await CaseAsync(client, home, stamp, 3, "编辑已有-追加动作", automation: false, dev,
            editExisting: true);
        await AiDraftCaseAsync(client, home, devices, stamp);

        await FinishAsync();
    }

    private static async Task FinishAsync()
    {
        File.WriteAllText(Path.Combine(_dir, "summary.txt"), Sb.ToString());
    }

    private static async Task CaseAsync(
        MijiaClient client, MijiaHome home, string stamp, int idx, string tag,
        bool automation, MijiaDevice dev, bool editExisting = false)
    {
        var name = $"ZZ-TEST-{stamp}-{idx}-可删";
        W($"===== [{idx}] {tag}（{name}） =====");
        string? newId = null;
        MijiaScene? editTarget = null;
        JsonObject? editTargetBackup = null;
        try
        {
            MijiaScene scene;
            if (editExisting)
            {
                // 找一条可编辑的手动场景，追加动作后原样保存（不删，只改回）
                var bundle = await client.GetSceneBundleAsync();
                editTarget = bundle.FirstOrDefault(s => !s.IsAutomation && s.Raw != null)
                    ?? throw new Exception("没有可编辑的手动场景");
                editTargetBackup = (JsonObject)editTarget.Raw.DeepClone();
                scene = editTarget;
                W($"编辑目标：{scene.Name} scene_id={scene.SceneId}");
            }
            else
            {
                scene = SceneDraftFactory.CreateBlank(home, automation, name);
            }

            if (scene.Raw?["scene_action"]?["actions"] is not JsonArray acts)
            { W("!! 没有 scene_action.actions"); return; }

            var write = new JsonObject { ["did"] = dev.Did, ["siid"] = 2, ["piid"] = 1, ["value"] = true };
            var action = SceneDraftFactory.BuildDevicePropAction(dev,
                new SpecPropertyDef
                {
                    Siid = 2, Piid = 1, Name = "on", Desc = "开关",
                    ServiceName = "switch", ServiceDesc = "开关", Format = "bool", Writable = true
                }, write, acts.Count + 1);
            acts.Add(action);
            W($"动作已追加：from={action["from"]} sa_id={action["sa_id"]}");

            if (!editExisting && automation)
            {
                if (scene.Raw?["scene_trigger"]?["triggers"] is not JsonArray trs)
                { W("!! 骨架里没有 scene_trigger.triggers"); return; }
                trs.Add(SceneTriggerCatalog.BuildTimerNode(8, 0, SceneTriggerCatalog.DowWorkday, 1));
                W("定时触发节点已加入（value_json=0 0 8 * * 1,2,3,4,5 *）");
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            newId = await client.SaveSceneAsync(scene, body =>
            {
                if (editExisting) return;
                body["name"] = name;
                body["enable"] = false;
                body["scene_id"] = "0";
                body["enable_push"] = false;
                body["common_use"] = false;
                body["create_time"] = now;
                body["update_time"] = now;
            });
            W($"✓ 保存成功 scene_id={newId}");
        }
        catch (Exception ex)
        {
            W($"✗ 保存失败：{ex.GetType().Name}: {Short(ex.Message)}");
        }

        // 编辑用例：把追加的动作从原场景里移除（恢复原状）；新建用例：读回 + 删除
        if (editExisting && editTarget?.Raw != null && editTargetBackup != null)
        {
            try
            {
                editTarget.Raw = editTargetBackup;
                await client.SaveSceneAsync(editTarget);
                W("已还原被编辑的场景");
            }
            catch (Exception ex)
            {
                W($"!! 还原失败（原场景多了一条测试动作，可手动删除）：{ex.Message}");
            }
        }
        else if (newId != null)
        {
            try
            {
                var bundle = await client.GetSceneBundleAsync();
                var created = bundle.FirstOrDefault(s => s.SceneId == newId);
                if (created?.Raw != null)
                {
                    File.WriteAllText(Path.Combine(_dir, $"{idx:D2}-{tag}.json"),
                        created.Raw.ToJsonString(Pretty));
                    W("云端读回已落盘");
                    await client.DeleteSceneAsync(created);
                    W("已删除测试对象");
                }
                else
                {
                    W("!! 列表里没读到刚创建的对象，需手动确认");
                }
            }
            catch (Exception ex)
            {
                W($"清理阶段异常：{ex.Message}");
            }
        }
        W("");
    }

    /// <summary>
    /// AI 草稿链路：IR → SceneMapper → 云端 create → readback（enable=false、条件、否则都存在）→ delete。
    /// 只用 [AI-TEST] 前缀，成功失败都会尝试清理。
    /// </summary>
    private static async Task AiDraftCaseAsync(MijiaClient client, MijiaHome home,
        System.Collections.Generic.List<MijiaDevice> devices, string stamp)
    {
        const int idx = 4;
        W("===== [4] AI 草稿-IR映射（条件+否则） =====");

        var deviceRefs = devices
            .Where(d => !string.IsNullOrEmpty(d.Did))
            .Select(d => new AiDeviceRef(home.Id, d.Did, d.Name, d.RoomName, d.IsOnline, d.Model, d.CategoryName))
            .ToList();

        MijiaDevice? target = null;
        SpecPropertyDef? powerProp = null;
        foreach (var device in devices)
        {
            if (string.IsNullOrEmpty(device.Did)) continue;
            var spec = await DeviceSpecService.GetAsync(client, device);
            var prop = spec?.Properties.FirstOrDefault(p => p.Name == "on" && p.Writable);
            if (prop == null) continue;
            target = device;
            powerProp = prop;
            break;
        }
        if (target == null || powerProp == null)
        {
            W("!! 没有找到带可写 on 属性的设备，跳过 AI 草稿用例");
            W("");
            return;
        }

        W($"测试设备：{target.Name} did={target.Did} on={powerProp.Siid}.{powerProp.Piid}");

        var name = $"[AI-TEST]-{stamp}-{idx}-可删";
        var ir = new AutomationIr
        {
            Kind = "automation",
            Name = name,
            HomeId = home.Id,
            Enabled = false,
            Triggers = [new AutomationTriggerIr { Type = "timer", Hour = 8, Minute = 0, Dow = 0 }],
            Conditions =
            [
                new AutomationConditionIr
                {
                    Did = target.Did, Capability = "power", Operator = "eq", Value = JsonValue.Create(true),
                },
            ],
            Actions =
            [
                new AutomationActionIr
                {
                    Type = "deviceProperty", Did = target.Did, Capability = "power", Value = JsonValue.Create(true),
                },
            ],
            ElseActions =
            [
                new AutomationActionIr
                {
                    Type = "deviceProperty", Did = target.Did, Capability = "power", Value = JsonValue.Create(false),
                },
            ],
        };

        string? newId = null;
        var deleted = false;
        try
        {
            var bundle = await client.GetSceneBundleAsync();
            var validationContext = new AiValidationContext
            {
                HomeId = home.Id,
                Devices = deviceRefs,
                Scenes = bundle.Select(s => new AiSceneRef(s.SceneId, s.Name, s.IsAutomation)).ToList(),
            };

            var mapper = new SceneMapper(
                home,
                did => devices.FirstOrDefault(d => d.Did == did),
                sid => bundle.FirstOrDefault(s => s.SceneId == sid),
                device => DeviceSpecService.GetAsync(client, device));

            var (draft, validation) = await mapper.BuildDraftAsync(ir, validationContext);
            if (draft == null)
            {
                W("!! IR 校验失败：" + string.Join("; ",
                    validation.Errors.Select(e => $"{e.Code} {e.Message}")));
                W("");
                return;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            newId = await client.SaveSceneAsync(draft, body =>
            {
                body["name"] = name;
                body["enable"] = false;
                body["scene_id"] = "0";
                body["enable_push"] = false;
                body["common_use"] = false;
                body["create_time"] = now;
                body["update_time"] = now;
            });
            W($"✓ AI 草稿保存成功 scene_id={newId}");

            var after = await client.GetSceneBundleAsync();
            var created = after.FirstOrDefault(s => s.SceneId == newId);
            if (created?.Raw == null)
            {
                W("!! 列表里没读到刚创建的草稿，需手动确认");
                return;
            }

            File.WriteAllText(Path.Combine(_dir, $"{idx:D2}-ai-draft.json"),
                created.Raw.ToJsonString(Pretty));
            var hasCondition = created.Raw["scene_condition"]?["conditions"] is JsonArray { Count: > 0 };
            var hasElse = created.Raw["scene_else_action"]?["actions"] is JsonArray { Count: > 0 };
            var hasTrigger = created.Raw["scene_trigger"]?["triggers"] is JsonArray { Count: > 0 };
            W($"读回：enable={created.Enable} trigger={hasTrigger} condition={hasCondition} else={hasElse}");

            await client.DeleteSceneAsync(created);
            deleted = true;
            W("已删除 AI 测试草稿");
        }
        catch (Exception ex)
        {
            W($"✗ AI 草稿用例失败：{ex.GetType().Name}: {Short(ex.Message)}");
        }
        finally
        {
            if (newId != null && !deleted)
            {
                try
                {
                    var after = await client.GetSceneBundleAsync();
                    var created = after.FirstOrDefault(s => s.SceneId == newId);
                    if (created != null)
                    {
                        await client.DeleteSceneAsync(created);
                        W("已在 finally 清理 AI 测试草稿");
                    }
                }
                catch (Exception ex)
                {
                    W($"!! 清理失败，请手动删除 {name}：{ex.Message}");
                }
            }
        }
        W("");
    }

    /// <summary>手动触发节点，严格照抄真实报文（欢迎场景）。</summary>
    private static JsonObject BuildUserTrigger() => new()
    {
        ["id"] = 1,
        ["order"] = 1,
        ["src"] = "user",
        ["key"] = "user.click",
        ["extra"] = "",
        ["name"] = "",
        ["value"] = "",
        ["value_type"] = 5,
        ["extra_json"] = new JsonObject
        {
            ["voice_alias"] = new JsonObject { ["alias"] = new JsonArray(), ["use_title"] = 1 }
        },
        ["value_json"] = null,
        ["protocol_type"] = 2,
        ["sc_id"] = 1,
        ["from"] = 0,
        ["value_operation"] = 0,
        ["std_sc_id"] = "",
        ["duration"] = 0,
        ["option_ids"] = new JsonArray(),
        ["data_ver"] = 0
    };

    /// <summary>云端报错串很长，保留内层 err 起始后的完整片段。</summary>
    private static string Short(string msg)
    {
        var i = msg.IndexOf("\"err\":", StringComparison.Ordinal);
        return i > 0 ? msg[(i + 7)..].Replace("\\", "").Replace("\"", "'") : msg;
    }
}
