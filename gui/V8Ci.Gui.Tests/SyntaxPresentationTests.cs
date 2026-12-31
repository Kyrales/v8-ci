using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class SyntaxPresentationTests
{
    [Fact]
    public void GroupedSyntaxDisplaysContextCountsAndKeepsDifferentLocationsSeparate()
    {
        using var summary = JsonDocument.Parse("""
            {"remarks":"plain export","issues":[
                {"display_group":"{Модуль(11,9)}: Ошибка","full_text":"{Модуль(11,9)}: Ошибка\n  <<?>> A (Проверка: Сервер)","severity":"ERROR","context":"Сервер"},
                {"display_group":"{Модуль(12,9)}: Ошибка","full_text":"{Модуль(12,9)}: Ошибка\n  <<?>> B (Проверка: Сервер)","severity":"ERROR","context":"Сервер"},
                {"display_group":"{Модуль(11,9)}: Ошибка","full_text":"{Модуль(11,9)}: Ошибка\n  <<?>> A (Проверка: Тонкий клиент)","severity":"ERROR","context":"Тонкий клиент"},
                {"display_group":"{Модуль(11,9)}: Ошибка","full_text":"{Модуль(11,9)}: Ошибка\n  <<?>> A (Проверка: Сервер)","severity":"ERROR","context":"Сервер"}
            ]}
            """);
        Assert.Equal("{Модуль(11,9)}: Ошибка · Сервер ×2, Тонкий клиент ×1\n" +
                     "  <<?>> A (Проверка: Сервер)\n" +
                     "  <<?>> A (Проверка: Тонкий клиент)\n" +
                     "{Модуль(12,9)}: Ошибка <<?>> B (Проверка: Сервер)\n", RunReader.SyntaxRemarks(summary.RootElement));
    }

    [Fact]
    public void RepeatedObjectDiagnosticsDisplayACountWithoutDuplicatingTheMessage()
    {
        using var summary = JsonDocument.Parse("""
            {"issues":[
                {"display_group":"Справочник.Тест Ошибка","full_text":"Справочник.Тест Ошибка","severity":"ERROR"},
                {"display_group":"Справочник.Тест Ошибка","full_text":"Справочник.Тест Ошибка","severity":"ERROR"}
            ]}
            """);
        Assert.Equal("Справочник.Тест Ошибка · Повторы ×2\n", RunReader.SyntaxRemarks(summary.RootElement));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SyntaxSummaryIncludesFilteredDiagnosticsAndInfraWithoutCounters(bool infra, bool legacy)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-syntax-summary-").FullName;
        try
        {
            const string relative = "results/diagnostics/syntax/attempt-1/summary.json";
            const string remarks = "Первое замечание\nВторое замечание\n";
            var summary = Encoding.UTF8.GetBytes(legacy
                ? """{"original":5,"excluded":3,"remaining":2,"completed":true,"issues":[{"full_text":"Первое  замечание "},{"full_text":"Второе замечание"}]}"""
                : JsonSerializer.Serialize(new { original = 5, excluded = 3, remaining = 2, completed = true, remarks }));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, relative))!);
            await File.WriteAllBytesAsync(Path.Combine(root, relative), summary);
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), """{"execution":{"mode":"graph","max_parallel":4},"nodes":[{"id":"v8.syntax","ordinal":0,"step":{"type":"built-in","kind":"v8.syntax"},"dependencies":[]}]}""");
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), JsonSerializer.Serialize(new {
                version = 1, lifecycle = new { phase = "terminal" }, terminal_exit = infra ? "infra" : "test",
                states = new Dictionary<string, object> { ["v8.syntax"] = new { state = infra ? "infra-failed" : "test-failed" } },
                attempt_history = new Dictionary<string, object> { ["v8.syntax"] = new[] { new { attempt = 1, outcome = infra ? "infra-failed" : "test-failed", duration_ms = 20 } } },
                artifacts = infra ? new Dictionary<string, object>() : new Dictionary<string, object> { ["syntax-summary"] = new { relative_path = relative, size = summary.Length, sha256 = Convert.ToHexString(SHA256.HashData(summary)).ToLowerInvariant() } }
            }));
            var observation = await new RunReader().ReadAsync(root, CancellationToken.None);
            Assert.False(observation.IsStale);
            Assert.Equal("graph", observation.ExecutionMode);
            Assert.Equal(4UL, observation.MaxParallel);
            var text = ResultSummary.TestResults(observation);
            Assert.Contains("Синтаксическая проверка", text);
            if (infra) Assert.Contains("Ошибка инфраструктуры", text);
            else
            {
                Assert.Equal("Синтаксическая проверка · Ошибок: 2 · пропущено: 3", text);
                var stage = Assert.Single(observation.Stages);
                var warningsOnly = observation with { Stages = [stage with { Counters = new TestCounters(5, 2, 0, 3, 0) }] };
                Assert.Contains("Ошибок: 0", ResultSummary.TestResults(warningsOnly));
                Assert.Equal(remarks, Assert.Single(observation.Stages).Syntax?.Remarks);
                await File.WriteAllTextAsync(Path.Combine(root, relative), "{}");
                Assert.True((await new RunReader().ReadAsync(root, CancellationToken.None)).IsStale);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
