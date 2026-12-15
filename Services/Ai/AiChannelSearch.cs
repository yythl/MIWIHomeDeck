// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Text;

namespace MIWIHomeDeck.Services.Ai;

/// <summary>只生成可信官方渠道的搜索入口；不判断在售，也不返回价格。</summary>
internal static class AiChannelSearch
{
    public static string Build(string keyword)
    {
        var k = (keyword ?? "").Trim();
        if (k.Length == 0) return "缺少要查询的商品关键词。";

        var q = Uri.EscapeDataString(k);
        var sb = new StringBuilder();
        sb.AppendLine($"「{k}」官方渠道搜索入口（是否在售、价格以打开后的页面为准）：");
        sb.AppendLine($"- 小米商城：https://www.mi.com/search?keyword={q}");
        sb.AppendLine($"- 小米有品：https://youpin.mi.com/search?keyword={q}");
        sb.AppendLine($"- 天猫：https://list.tmall.com/search_product.htm?q={q}");
        sb.AppendLine($"- 京东：https://search.jd.com/Search?keyword={q}");
        sb.AppendLine("请认准“自营/官方旗舰店”，不要从第三方店铺下单。");
        return sb.ToString().TrimEnd();
    }
}
