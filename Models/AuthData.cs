// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace MIWIHomeDeck.Models;

/// <summary>登录凭证，持久化到 %APPDATA%/Feiyu/MIWIHomeDeck/auth.json。
/// Windows 用 DPAPI 加密、macOS 用本机密钥派生的 AES-256-GCM 加密（都不落明文）。</summary>
public class AuthData
{
    [JsonPropertyName("ssecurity")] public string SSecurity { get; set; } = "";
    [JsonPropertyName("userId")] public string UserId { get; set; } = "";
    [JsonPropertyName("cUserId")] public string CUserId { get; set; } = "";
    [JsonPropertyName("serviceToken")] public string ServiceToken { get; set; } = "";
    [JsonPropertyName("passToken")] public string PassToken { get; set; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("ua")] public string UA { get; set; } = "";
    [JsonPropertyName("pass_o")] public string PassO { get; set; } = "";
    [JsonPropertyName("expireTime")] public long ExpireTime { get; set; }

    /// <summary>与 auth.generation 配对的凭据代次：彻底退出时轮换，
    /// 提前复制、事后放回来的旧 auth.json 会因代次不符被拒绝加载。</summary>
    [JsonPropertyName("generation")] public string Generation { get; set; } = "";
}
