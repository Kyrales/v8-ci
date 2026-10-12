namespace V8Ci.Gui.Projects;

internal static class ImportFieldRules
{
    internal static bool FreeCommand(string format, IReadOnlyList<string> keys) => format == "orchestrator" &&
        (keys.Count >= 4 && keys[0] == "pipelines" || keys.Count >= 4 && keys[0] == "prepare" && keys[1] == "after") &&
        (keys[3] == "command" || keys[3] == "args");
    internal static bool CredentialFreeConnection(string value)
    {
        try
        {
            var connection = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = value };
            var keys = connection.Keys.Cast<string>().ToArray();
            if (keys.Any(key => key.ToLowerInvariant() is not ("file" or "srvr" or "ref"))) return false;
            bool Present(string key) => connection.TryGetValue(key, out var entry) && !string.IsNullOrWhiteSpace(entry?.ToString());
            return Present("file") && !connection.ContainsKey("srvr") && !connection.ContainsKey("ref") ||
                Present("srvr") && Present("ref") && !connection.ContainsKey("file");
        }
        catch (ArgumentException) { return false; }
    }
    private static readonly HashSet<string> commonVaPaths = new(StringComparer.Ordinal)
    {
        "КаталогФич", "КаталогПроекта", "ИмяФайлаЛогВыполненияСценариев", "ПутьКФайлуДляВыгрузкиСтатусаВыполненияСценариев"
    };
    private static readonly HashSet<string> nativeVaPaths = new(StringComparer.Ordinal)
    {
        "КаталогДляЗаписиВидеоВыполненияТестов", "ИмяКаталогаЛогОшибок", "КаталогВыгрузкиСкриншотов",
        "КаталогКешОзвучкиДляИнтерактивнойСправки", "КлиентТестирования.ПутьКadb", "КлиентТестирования.КаталогФайловВыводаСлужебныхСообщений",
        "ОтчетAllure.КаталогВыгрузкиAllure", "ОтчетAllure.КаталогВыгрузкиAllureБазовый",
        "ОтчетAllure.КаталогОтносительноКоторогоНадоСтроитьИерархию",
        "ОтчетJUnit.КаталогВыгрузкиJUnit", "ОтчетCucumber.КаталогВыгрузкиCucumberJson", "ОтчетСППР.КаталогВыгрузкиСППР",
        "ИнструкцияHTML.КаталогВыгрузкиИнструкцийHTML", "ИнструкцияMarkdown.КаталогВыгрузкиИнструкцийMarkdown",
        "ЗаписьВидео.КаталогВыгрузкиИнструкцийВидео", "ОтчетOtusJenkinsExampleEDT.КаталогВыгрузкиOtusJenkinsExampleEDT"
        , "ЗаписьВидео.ЗаписьВидеоКаталогДляВременныхФайлов", "ЗаписьВидео.ЗаписьВидеоКаталогМузыки", "ЗаписьВидео.ЗаписьВидеоПутьКДвижкуTTS",
        "ЗаписьВидео.ЗаписьВидеоПутьКОбработкеДвижкаTTS", "ЗаписьВидео.ЗаписьВидеоПутьКСлайдуЗаголовок", "ЗаписьВидео.ЗаписьВидеоПутьКСлайдуФинал",
        "SikuliXServer.КаталогДляГенерацииКартинок"
    };
    private static readonly HashSet<string> runnerVaPaths = new(StringComparer.Ordinal)
    {
        "ВыводитьСообщенияВФайл", "КаталогПоискаВерсииПлатформы", "EpfДляИнициализацияБазы", "ПараметрыДляИнициализацияБазы",
        "ПутьКVanessaBehavior", "КаталогиБиблиотек.*", "КаталогOutputAllureБазовый", "КаталогOutputjUnit",
        "КаталогOutputCucumberJson", "КаталогOutputСкриншоты", "КаталогИсполняемогоФайла", "ИмяФайлаPIDTestManager",
        "ИмяФайлаВнешнихКомандФреймворка", "КаталогOutputИнструкцияHTML", "КаталогOutputИнструкцияMarkdown",
        "КаталогOutputИнструкцияВидео", "КаталогИнструментов", "КаталогOutputAllure"
    };
    internal static bool IsVa(string format) => format is "vanessa" or "vanessa-runner";
    internal static bool Login(string format, IReadOnlyList<string> keys) => format is "orchestrator" or "runner" or "runner-local" &&
        keys.LastOrDefault() == "user" && keys.Any(key => key is "infobase" or "infobases" or "dbms" or "cluster_auth" or "auth");
    internal static bool Connection(string format, IReadOnlyList<string> keys) =>
        format is "runner" or "runner-local" && keys.LastOrDefault() == "connection" || IsVa(format) && keys.LastOrDefault() is "СтрокаПодключенияКБазе" or "ПутьКИнфобазе";
    internal static bool LaunchArguments(string format, IReadOnlyList<string> keys) => IsVa(format) && keys.LastOrDefault() is
        "ДопПараметры" or "ДополнительныеПараметрыЗапускаКлиентаТестирования" or "КлючиОтладки";
    internal static bool VaPath(string format, IReadOnlyList<string> keys)
    {
        if (!IsVa(format)) return false;
        var path = string.Join('.', keys.Select(key => int.TryParse(key, out _) ? "*" : key));
        return commonVaPaths.Contains(path) || (format == "vanessa" ? nativeVaPaths : runnerVaPaths).Contains(path);
    }
    internal static bool RuntimePath(string value) => new[] { "$workspaceRoot", "$instrumentsRoot" }.Any(token => value == token ||
        value.StartsWith(token + "/", StringComparison.Ordinal) || value.StartsWith(token + "\\", StringComparison.Ordinal));
}
