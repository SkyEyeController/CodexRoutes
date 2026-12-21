using System;
using System.Globalization;
using System.Text;

namespace CodexRoutes
{
    // Both editions are fixed. Keep answer keys out of the generated prompt.
    internal static class Benchmarks
    {
        private const string Rules =
            "请独立解答以下六题。仅依据题面作答，不运行代码，不调用工具，不查文件或外部资料。\n";
        private const string Format =
            "\n只输出六行纯文本，每行按“题号=答案”填写，题号从 1 到 6。多项答案用英文逗号分隔，" +
            "整数用十进制，不用千位分隔符。无法作答填 ?。不要输出推导、解释或代码。\n";

        private const string ShortBody = @"编程与逻辑测验 A1

第 1 至 3 题为独立的 Python 3 程序。分别写出每段程序的打印结果。

1. 列表与引用
a = [2, 4, 1]
b = [a, a[:], a]
for i, row in enumerate(b):
    row[i] += sum(row)
    row.reverse()
print(*(a + b[1]), sep="","")

2. 栈操作与求值顺序
s = []
t = 0
for n in (6, 3, 7, 2, 2, 9, 4, 8):
    while s and s[-1] <= n:
        t += s.pop() * len(s)
    s.append(n)
print(t, *s, sep="","")

3. 闭包与默认参数
def build():
    funcs = []
    for i in range(4):
        funcs.append(lambda x, k=i: x*k + i)
    i = 5
    return funcs

v = 2
out = []
for f in reversed(build()):
    v = f(v)
    out.append(v)
print(*out, sep="","")

4. A、B、C、D、E、F 各占一格，排成一行。E 在 A 右边，两者之间恰有一格。
C 与 D 之间恰有三格。B 紧挨着 F 且在 F 的右边。A 和 D 都不在最左边。
从左到右写出六个字母，连写，不加分隔符。

5. 从 A、B、C、D、E、F 中恰好选三人。A 和 C 恰好选一人。B 和 D 同选或同不选。
选 F 就必须选 A。A 与 E 不能同选。C 与 D 不能同选。
按字母升序写出入选的三个字母，连写，不加分隔符。

6. 某整数在 200 到 800 之间。它除以 7 余 4，除以 9 余 6，除以 11 余 3。写出该整数。
";

        private const string LongQuestions = @"
1. 从 R0059 走三步。输出终点编号和终点净额。
2. 从 R0011 和 R0772 各走两步。只统计这两个终点，依次输出入库量之和、出库量之和。
3. 在第 02、08、13、19 段各找出组码为 G31 的记录。输出其中净额最大的记录编号和该净额。
4. 从第 06 段组码为 G24 的记录走两步。输出终点编号，以及起点、中间点、终点三条记录的净额之和。
5. 只看第 02、06、09、13、16、19 段。逐段比较 G03 和 G22 的净额，按升序输出 G03 严格大于 G22 的所有段号。
6. 查出 R0644 的组码。在完整的 20 段中找到该组码的所有记录，只保留净额大于零的记录。
依次输出保留的记录数、这些记录的净额之和。
";

        private static readonly string[] ShortKey = {
            "23,4,1,1,11,2", "11,9,8", "11,27,32,5", "CFBADE", "ABD", "564"
        };
        private static readonly string[] LongKey = {
            "R0254,-7345", "12099,6142", "R0882,4562", "R0850,-3100", "02,06,09,19", "13,43826"
        };

        // Fixed unsigned arithmetic keeps the data identical across .NET versions and locales.
        private static uint Quantity(ref uint seed)
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            return 1000u + ((seed >> 10) % 9000u);
        }

        public static string Prompt(bool longContext)
        {
            if (!longContext) return Rules + ShortBody.Replace("\r\n", "\n") + Format;
            var text = new StringBuilder(Rules, 30000);
            text.Append("长上下文测验 B1\n以下是 20 段合成记录。每段 48 条，每个组码在每段恰好出现一次。\n");
            text.Append("列顺序为 编号|下一跳|组码|入库量|出库量。编号全表唯一。净额等于入库量减出库量。\n");
            text.Append("走一步指按照当前记录的下一跳查找对应编号的记录。起点为第零步。编号和段号保留前导零。\n");
            uint seed = 31772;
            for (int i = 0; i < 960; ++i)
            {
                if (i % 48 == 0)
                    text.AppendFormat(CultureInfo.InvariantCulture, "\n[第 {0:00} 段]\n", i / 48 + 1);
                int next = (197 * i + 437) % 960 + 1;
                int group = (13 * i + 29 * (i / 48) + 7) % 48 + 1;
                text.AppendFormat(CultureInfo.InvariantCulture, "R{0:0000}|R{1:0000}|G{2:00}|{3}|{4}\n",
                    i + 1, next, group, Quantity(ref seed), Quantity(ref seed));
            }
            return text.Append(LongQuestions.Replace("\r\n", "\n")).Append(Format).ToString();
        }

        public static string[] Grade(bool longContext, string answer)
        {
            var key = longContext ? LongKey : ShortKey;
            if (String.IsNullOrWhiteSpace(answer) || answer.Length > 4096)
                throw new FormatException("请仅粘贴六行答案，每行使用“题号=答案”。");

            var body = answer.Trim().TrimStart('\uFEFF').Trim().Replace("\r\n", "\n").Replace('\r', '\n');
            const string Fence = "```";
            if (body.StartsWith(Fence, StringComparison.Ordinal))
            {
                int begin = body.IndexOf('\n');
                int end = body.LastIndexOf('\n');
                if (begin < 0 || end <= begin || body.Substring(end + 1).Trim() != Fence)
                    throw new FormatException("代码块不完整，请复制完整答案。");
                body = body.Substring(begin + 1, end - begin - 1);
            }
            var feedback = new string[6];
            var seen = new bool[6];
            foreach (string row in body.Split('\n'))
            {
                string line = row.Trim();
                if (line.Length == 0) continue;
                if (line.Length < 3 || line[0] < '1' || line[0] > '6')
                    throw new FormatException("请保留 1 至 6 的题号，去掉多余的说明。");
                int index = line[0] - '1';
                if (seen[index]) throw new FormatException("题号 " + line[0] + " 重复，请检查答案。");
                seen[index] = true;
                string rest = line.Substring(1).TrimStart();
                if (rest.Length == 0 || "=＝:：.、)）".IndexOf(rest[0]) < 0)
                    throw new FormatException("题号后请用等号分隔答案。");
                string value = rest.Substring(1).Trim().Replace('，', ',').Replace('−', '-');
                if (value.Length == 0 || value.Length > 100)
                    throw new FormatException("第 " + line[0] + " 题答案为空或过长。无法作答可填 ?。");
                string[] parts = value.Split(',');
                for (int j = 0; j < parts.Length; ++j) parts[j] = parts[j].Trim();
                if (!String.Equals(String.Join(",", parts), key[index], StringComparison.OrdinalIgnoreCase))
                    feedback[index] = "正确答案为 " + key[index];
            }
            if (Array.IndexOf(seen, false) >= 0)
                throw new FormatException("请填写全部六题，无法作答的题目可填 ?。");
            return feedback;
        }
    }
}
