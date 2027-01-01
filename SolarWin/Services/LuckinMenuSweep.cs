namespace SolarWin.Services;

/// <summary>
/// 瑞幸咖啡菜单全量枚举的查询计划器（纯逻辑、无 UI 依赖，供单测直连）。
/// 实测契约：searchProductForMcp 只收 {deptId, query}（tools/list 的 inputSchema additionalProperties:false），
/// 无分页参数且每次最多返回 3 条推荐——全量菜单只能靠大量互补查询的并集去重逼近：
/// 种子词轮覆盖品类/风味/豆种主线，之后每轮从已发现商品名派生 2 字滑窗词根继续扩展，
/// 直到整轮无新增（收敛）或触达轮次/查询预算上限。
/// </summary>
internal static class LuckinMenuSweep
{
    /// <summary>最大扫描轮数：种子轮 + 3 轮派生扩展。</summary>
    internal const int MaxRounds = 4;

    /// <summary>全局查询预算。RunAsync 有 120s 应用层超时，4 并发下 300 次查询约 45-75s，留足余量。</summary>
    internal const int MaxQueries = 300;

    /// <summary>种子查询词。[0] 用作首轮单独查询（先出首屏），其余进入第 1 轮并行波。</summary>
    internal static readonly string[] SeedQueries =
    [
        "全部在售咖啡菜单",
        // 品类
        "拿铁", "美式", "澳瑞白", "馥芮白", "摩卡", "玛奇朵", "卡布奇诺", "康宝蓝", "Dirty", "冰吸",
        "冷萃", "手冲", "SOE", "意式", "黑咖", "浓缩", "果咖", "茶咖", "气泡美式", "瑞纳冰",
        "新品咖啡", "经典咖啡", "冰咖啡", "热咖啡", "无奶黑咖啡",
        // 奶基 / 产品线
        "生椰", "丝绒", "厚乳", "厚椰乳", "燕麦", "椰青", "黄油", "布列夫", "马斯卡彭", "生酪", "芝士", "奶油",
        // 风味
        "焦糖", "香草", "榛果", "抹茶", "黑巧", "白巧", "巧克力", "曲奇", "提拉米苏", "慕斯", "可可",
        // 水果
        "橙C", "香橙", "西柚", "柚C", "柠檬", "草莓", "蓝莓", "树莓", "莓果", "白桃", "葡萄", "芒果", "菠萝", "苹果", "西梅",
        // 花香 / 茶底
        "桂花", "茉莉", "山茶花", "龙井",
        // 豆种 / 产品系
        "埃塞", "耶加雪菲", "曼特宁", "云南", "拼配", "精品", "小黑杯", "大师", "特调", "挂耳",
        // 酒香
        "酒香", "威士忌", "白兰地", "桶香"
    ];

    /// <summary>新品/季节限定兜底探测词：在已知词典定向探测后补发少量高频上新词，兼顾新门店秒开与新品发现。</summary>
    internal static readonly string[] NoveltyProbeQueries =
    [
        "全部在售咖啡菜单",
        "新品咖啡", "季限定"
    ];

    /// <summary>最大定向词典探测预算（远低于盲扫 300 次）。</summary>
    internal const int MaxDictionaryProbeQueries = 64;

    /// <summary>
    /// 基于跨门店沉淀的已知商品名词典生成高命中定向探测查询（替代 4 轮 2 字滑窗盲扫）：
    /// searchProductForMcp 每次最多返回 3 条且无分页，宽泛词（如“拿铁”）会被截断在 3 条；
    /// 因此优先贪心选取命中数在 1..3 之间的高区分度词根（3~4 字前缀/子串或完整去括注品名），
    /// 用约 30~45 次查询即可覆盖上百款已知饮品，较盲扫减少 6x~10x RPC 往返。
    /// </summary>
    internal static IReadOnlyList<string> BuildDictionaryProbeQueries(
        IEnumerable<string> knownProductNames,
        ISet<string> issued,
        int maxQueries = MaxDictionaryProbeQueries)
    {
        ArgumentNullException.ThrowIfNull(knownProductNames);
        ArgumentNullException.ThrowIfNull(issued);
        if (maxQueries <= 0 || issued.Count >= MaxQueries) return [];

        var canonicalNames = knownProductNames
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(CanonicalizeProductName)
            .Where(static n => n.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (canonicalNames.Count == 0) return [];

        // Build candidate -> matching product indices map.
        var candidateHits = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var idx = 0; idx < canonicalNames.Count; idx++)
        {
            var name = canonicalNames[idx];
            var perNameTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (name.Length <= 6)
            {
                perNameTokens.Add(name);
            }

            foreach (var len in new[] { 4, 3, 2, 1 })
            {
                if (name.Length < len) continue;
                for (var pos = 0; pos + len <= name.Length; pos++)
                {
                    var slice = name.Substring(pos, len);
                    if (len == 1)
                    {
                        if (!IsCjk(slice[0])) continue;
                    }
                    else if (!IsQueryableToken(slice))
                    {
                        continue;
                    }
                    perNameTokens.Add(slice);
                }
            }

            foreach (var token in perNameTokens)
            {
                if (issued.Contains(token)) continue;
                if (!candidateHits.TryGetValue(token, out var list))
                {
                    list = [];
                    candidateHits[token] = list;
                }
                list.Add(idx);
            }
        }

        // Also map any already-matching multi-product tokens across canonicalNames accurately,
        // and prune 1-char tokens that are either singletons (prefer full/longer name) or too broad (>4 hits).
        var toRemove = new List<string>();
        foreach (var (token, list) in candidateHits)
        {
            for (var idx = 0; idx < canonicalNames.Count; idx++)
            {
                if (!list.Contains(idx) && canonicalNames[idx].Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(idx);
                }
            }

            if (token.Length == 1 && (list.Count < 2 || list.Count > 4))
            {
                toRemove.Add(token);
            }
        }

        foreach (var key in toRemove)
        {
            candidateHits.Remove(key);
        }

        var covered = new bool[canonicalNames.Count];
        var remaining = canonicalNames.Count;
        var selected = new List<string>(Math.Min(maxQueries, canonicalNames.Count));

        while (remaining > 0 && selected.Count < maxQueries && issued.Count < MaxQueries)
        {
            string? bestToken = null;
            var bestScore = int.MinValue;
            List<int>? bestList = null;

            foreach (var (token, indices) in candidateHits)
            {
                if (issued.Contains(token)) continue;

                var uncoveredHits = 0;
                var totalHits = indices.Count;
                for (var i = 0; i < indices.Count; i++)
                {
                    if (!covered[indices[i]]) uncoveredHits++;
                }

                if (uncoveredHits == 0) continue;

                // Maximize uncovered products discovered per RPC (MCP returns up to 3 items per query):
                // 1) Non-truncating 3-hit & 2-hit stems (totalHits <= 3, uncovered >= 2) guarantee 2-3 items with 0 truncation.
                // 2) Small cluster stems (totalHits in 4..7 with uncovered >= 3) yield ~2.5-3 items in 1 RPC — strictly better than 1-item queries!
                // 3) Exact 1-item tokens are only emitted once multi-item stems are exhausted; broad category words (>10 hits) stay last.
                int score;
                if (totalHits <= 3)
                {
                    score = uncoveredHits * 10_000 - (totalHits - uncoveredHits) * 200 + Math.Min(token.Length, 6) * 10;
                }
                else if (totalHits <= 7 && uncoveredHits >= 2)
                {
                    var expectedYield = Math.Min(3, uncoveredHits);
                    score = expectedYield * 8_500 - (totalHits - 3) * 600 - (totalHits - uncoveredHits) * 300;
                }
                else
                {
                    var expectedYield = Math.Min(3, uncoveredHits);
                    score = expectedYield * 1_500 - (totalHits - 3) * 250;
                }

                if (score > bestScore
                    || (score == bestScore && bestToken is not null && string.CompareOrdinal(token, bestToken) < 0))
                {
                    bestScore = score;
                    bestToken = token;
                    bestList = indices;
                }
            }

            if (bestToken is null || bestList is null)
            {
                // Fallback: emit exact canonical name for first remaining uncovered product.
                for (var idx = 0; idx < canonicalNames.Count; idx++)
                {
                    if (covered[idx]) continue;
                    var exact = canonicalNames[idx];
                    covered[idx] = true;
                    remaining--;
                    if (issued.Add(exact))
                    {
                        selected.Add(exact);
                    }
                    break;
                }
                continue;
            }

            if (issued.Add(bestToken))
            {
                selected.Add(bestToken);
            }

            // If totalHits <= 3, MCP returns all matching products without truncation -> mark all covered.
            // If totalHits > 3, conservatively mark at most 3 uncovered products so remaining ones still get a specific probe.
            var markBudget = bestList.Count <= 3 ? bestList.Count : 3;
            for (var i = 0; i < bestList.Count && markBudget > 0; i++)
            {
                var target = bestList[i];
                if (!covered[target])
                {
                    covered[target] = true;
                    remaining--;
                    markBudget--;
                }
            }
        }

        // Append novelty probes within remaining budget so newly launched seasonal items are also discovered.
        foreach (var novelty in NoveltyProbeQueries)
        {
            if (selected.Count >= maxQueries || issued.Count >= MaxQueries) break;
            if (issued.Add(novelty))
            {
                selected.Add(novelty);
            }
        }

        return selected;
    }

    internal static string CanonicalizeProductName(string raw)
        => StripParenthetical(raw).Trim();

    /// <summary>构造第 round 轮要并行发出的查询波（入选查询同时记入 issued 占用预算）。
    /// round=1 返回尚未发出的种子词；round≥2 从已发现商品名派生 2 字滑窗词根。
    /// 返回空列表表示扫描应结束：超出轮次上限 / 预算耗尽 / 没有新查询可发。</summary>
    internal static IReadOnlyList<string> BuildWave(int round, IEnumerable<string> productNames, ISet<string> issued)
    {
        if (round < 1 || round > MaxRounds || issued.Count >= MaxQueries) return [];

        var wave = new List<string>();
        var candidates = round == 1 ? SeedQueries : DeriveQueries(productNames);
        foreach (var query in candidates)
        {
            if (issued.Count >= MaxQueries) break;
            if (issued.Add(query)) wave.Add(query);
        }
        return wave;
    }

    /// <summary>从商品名派生查询词根：去掉（首创）之类括注后取 2 字滑窗，
    /// 只保留纯 CJK 或纯 ASCII 字母的窗口（“C美”这类混排窗口没有匹配价值）。</summary>
    private static IEnumerable<string> DeriveQueries(IEnumerable<string> productNames)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in productNames)
        {
            var name = StripParenthetical(raw);
            for (var i = 0; i + 2 <= name.Length; i++)
            {
                var slice = name.Substring(i, 2);
                if (!IsQueryableSlice(slice)) continue;
                if (seen.Add(slice)) yield return slice;
            }
        }
    }

    private static string StripParenthetical(string name)
    {
        var cut = name.IndexOfAny('（', '(');
        return cut > 0 ? name[..cut] : name;
    }

    private static bool IsQueryableSlice(string slice)
        => slice.All(IsCjk) || slice.All(char.IsAsciiLetter);

    private static bool IsQueryableToken(string token)
    {
        if (token.Length < 2) return false;
        if (token.Length == 2) return IsQueryableSlice(token);
        // 3+ 字词根允许“橙C美式”等含字母/汉字组合，但不允许纯空白或控制字符
        var hasLetterOrCjk = false;
        foreach (var c in token)
        {
            if (char.IsWhiteSpace(c)) return false;
            if (IsCjk(c) || char.IsAsciiLetterOrDigit(c))
            {
                hasLetterOrCjk = true;
            }
        }
        return hasLetterOrCjk;
    }

    private static bool IsCjk(char c) => c >= '\u4E00' && c <= '\u9FFF';
}
