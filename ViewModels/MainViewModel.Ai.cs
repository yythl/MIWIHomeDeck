// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MIWIHomeDeck.Models;
using MIWIHomeDeck.Models.Ai;
using MIWIHomeDeck.Services;
using MIWIHomeDeck.Services.Ai;

namespace MIWIHomeDeck.ViewModels;

/// <summary>
/// AI 助手与主界面的胶水：只提供当前家庭设备快照，不把设备/场景逻辑搬进 AI 页。
/// </summary>
public partial class MainViewModel
{
    private void InitAiGlue()
    {
        Ai.HomeSnapshotProvider = CaptureAiHome;
        Ai.DevicePowerWriter = WriteAiDevicePowerAsync;
        Ai.SpeakerCommandSender = WriteAiSpeakerCommandAsync;
        Ai.SceneProvider = CaptureAiScenes;
        Ai.SceneDraftOpener = OpenAiSceneDraftAsync;
        Ai.NotifyHomeChanged(SelectedHome?.Id ?? "");
    }

    /// <summary>场景 / 自动化只读快照：只给当前家庭的名称与类型，用于 AI 查询与引用。</summary>
    private IReadOnlyList<AiSceneRef> CaptureAiScenes()
    {
        var homeId = SelectedHome?.Id ?? "";
        return _scenes
            .Where(s => string.IsNullOrEmpty(homeId) || string.Equals(s.HomeId, homeId, StringComparison.Ordinal))
            .Select(s => new AiSceneRef(s.SceneId, s.Name, s.IsAutomation))
            .ToList();
    }

    /// <summary>控制模式的写通道：只接受用户已在确认卡片上批准的单个设备开关。</summary>
    private async Task<string> WriteAiDevicePowerAsync(string did, bool on, CancellationToken cancellationToken)
    {
        if (_client is not { } client)
            return "未登录，无法控制设备。";

        var device = _allDevices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal));
        if (device == null)
            return "没有找到这台设备，可能已从米家移除。";
        if (!device.IsOnline)
            return $"{device.Name} 当前离线，指令没有下发。";

        try
        {
            await client.SetPowerAsync(device, on);
            device.IsOn = on;
            return $"{device.Name} 已{(on ? "打开" : "关闭")}。";
        }
        catch (Exception ex)
        {
            return $"控制失败：{ex.Message}";
        }
    }

    /// <summary>控制模式的小爱通道：按房间找在线且支持文本指令的小爱，静默下发。</summary>
    private async Task<string> WriteAiSpeakerCommandAsync(string room, string text,
        CancellationToken cancellationToken)
    {
        if (_client is not { } client)
            return "未登录，无法向小爱下发指令。";
        if (string.IsNullOrWhiteSpace(text))
            return "缺少要下发的语音指令。";

        var homeId = SelectedHome?.Id ?? "";
        var speakers = _allDevices
            .Where(d => d.IsSpeaker && d.IsOnline && d.HasTextDirective)
            .Where(d => string.IsNullOrEmpty(homeId) || string.IsNullOrEmpty(d.HomeId) ||
                        string.Equals(d.HomeId, homeId, StringComparison.Ordinal))
            .ToList();

        MijiaDevice? speaker;
        if (!string.IsNullOrWhiteSpace(room))
        {
            var wanted = room.Trim();
            speaker = speakers.FirstOrDefault(d =>
                string.Equals(d.RoomName?.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
            if (speaker == null)
            {
                if (speakers.Count == 0) return "当前家庭没有在线且支持文本指令的小爱音箱。";
                var available = string.Join("、", speakers.Select(s =>
                    string.IsNullOrWhiteSpace(s.RoomName) ? s.Name : $"{s.RoomName}（{s.Name}）"));
                return $"「{wanted}」没有找到在线且支持文本指令的小爱音箱。可用的小爱：{available}";
            }
        }
        else
        {
            speaker = DefaultSpeaker;
            if (speaker is not { IsOnline: true, HasTextDirective: true })
                speaker = speakers.FirstOrDefault();
        }
        if (speaker == null)
            return "当前家庭没有在线且支持文本指令的小爱音箱。";

        try
        {
            await client.SendTextDirectiveAsync(speaker.TargetDid, speaker.TextDirectiveSiid,
                speaker.TextDirectiveAiid, text, silent: true);
            return $"已让{speaker.Name}静默执行：{text}";
        }
        catch (Exception ex)
        {
            return $"小爱指令下发失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 设计模式的落地点：IR 校验通过后生成停用草稿并交给现有场景编辑器，保存仍走用户确认。
    /// 本轮没有真实模型调用方，保留给批次 8 接入 Provider 后使用。
    /// </summary>
    public async Task<(bool Ok, string Message)> OpenAiSceneDraftAsync(AutomationIr ir,
        CancellationToken cancellationToken = default)
    {
        if (_client is not { } client)
            return (false, "未登录，无法创建云端草稿。");
        if (SelectedHome is not { } option)
            return (false, "未选择家庭，无法创建云端草稿。");

        var home = new MijiaHome { Id = option.Id, Name = option.Name, Uid = option.Uid };
        var snapshot = CaptureAiHome();
        var validationContext = new AiValidationContext
        {
            HomeId = home.Id,
            Devices = snapshot.Devices,
            Scenes = _scenes
                .Where(s => string.IsNullOrEmpty(s.HomeId) || string.Equals(s.HomeId, home.Id, StringComparison.Ordinal))
                .Select(s => new AiSceneRef(s.SceneId, s.Name, s.IsAutomation))
                .ToList(),
            ExistingAutomationCount = _scenes.Count(s => string.Equals(s.HomeId, home.Id, StringComparison.Ordinal) &&
                                                          s.IsAutomation),
            CanWriteAutomation = true,
        };

        var mapper = new SceneMapper(
            home,
            did => _allDevices.FirstOrDefault(d => string.Equals(d.Did, did, StringComparison.Ordinal)),
            sceneId => _scenes.FirstOrDefault(s => string.Equals(s.SceneId, sceneId, StringComparison.Ordinal)),
            device => DeviceSpecService.GetAsync(client, device));

        var (draft, validation) = await mapper.BuildDraftAsync(ir, validationContext, cancellationToken);
        if (draft == null)
        {
            AiAuditLog.Write(new AiAuditEntry
            {
                Mode = "Design",
                IrJson = JsonSerializer.Serialize(ir),
                ValidationCodes = string.Join(",", validation.Errors.Select(e => e.Code).Distinct()),
                Result = "validation-failed",
            });
            return (false, string.Join("\n", validation.Errors.Select(e => $"[{e.Code}] {e.Message}")));
        }

        AiAuditLog.Write(new AiAuditEntry
        {
            Mode = "Design",
            IrJson = JsonSerializer.Serialize(ir),
            Result = "draft-opened",
        });
        await OpenSceneEditorCoreAsync(draft, isNew: true);
        return (true, "草稿已生成并打开编辑器，确认后才会保存。");
    }

    private AiHomeSnapshot CaptureAiHome()
    {
        var home = SelectedHome;
        var homeId = home?.Id ?? "";
        var devices = new List<AiDeviceRef>(_allDevices.Count);

        foreach (var device in _allDevices)
        {
            if (string.IsNullOrEmpty(device.Did)) continue;

            var deviceHomeId = string.IsNullOrEmpty(device.HomeId) ? homeId : device.HomeId;
            if (!string.IsNullOrEmpty(homeId) && !string.Equals(deviceHomeId, homeId, StringComparison.Ordinal))
                continue;

            devices.Add(new AiDeviceRef(
                deviceHomeId,
                device.Did,
                device.Name,
                device.RoomName,
                device.IsOnline,
                device.Model,
                device.CategoryName,
                device.IsControllable ? device.IsOn : null,
                device.IsLightLike ? device.Brightness : null));
        }

        return new AiHomeSnapshot
        {
            HomeId = homeId,
            HomeName = home?.Name ?? HomeName,
            Devices = devices,
        };
    }
}
