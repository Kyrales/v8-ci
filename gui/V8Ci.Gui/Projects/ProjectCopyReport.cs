using System.Text;

namespace V8Ci.Gui.Projects;

internal static class ProjectCopyReport
{
    internal static string Render(ProjectCopyPlan plan,string backupPath)
    {
        static string Text(string? text)=>System.Net.WebUtility.HtmlEncode(text??"—").Replace("\r"," ").Replace("\n"," ").Replace("`","&#96;").Replace("[","&#91;").Replace("]","&#93;");
        var report=new StringBuilder("# Перенос настроек v8-ci\n\n");
        report.AppendLine("Источник: "+Text(plan.Request.SourceRepository));
        report.AppendLine("Назначение: "+Text(plan.Request.Target.RepositoryPath));
        report.AppendLine("Время (UTC): "+DateTimeOffset.UtcNow.ToString("O"));
        report.AppendLine("\nРезультат: настройки скопированы и сохранены. Замечания не блокируют сохранение.\n");
        report.AppendLine("## Скопировано\n");
        foreach(var name in plan.Files.Where(file=>file.Desired is not null).Select(file=>
            ProjectCopy.Inside(plan.Request.Target.RepositoryPath,file.TargetPath)?System.IO.Path.GetRelativePath(plan.Request.Target.RepositoryPath,file.TargetPath):"Пользовательские настройки").Distinct(StringComparer.OrdinalIgnoreCase))
            report.AppendLine("- "+Text(name));
        report.AppendLine("\n## Автоматически адаптировано\n");
        foreach(var item in plan.Adaptations)report.AppendLine("- "+Text(item.RelativeFile)+" · "+Text(item.Field)+": "+Text(item.Action));
        report.AppendLine("\n## Что проверить или доперенести\n");
        if(plan.Issues.Count==0)report.AppendLine("Замечаний нет.");
        foreach(var issue in plan.Issues)report.AppendLine("- ["+Text(issue.Code)+"] "+Text(issue.RelativeFile)+" · "+Text(issue.Field)+": "+Text(issue.Action));
        report.AppendLine("\n## Общие ресурсы\n");
        report.AppendLine("Подключения, образы, базы и адреса CI/Allure сохранены как в источнике. Для того же проекта Allure используется общий каталог блокировок.");
        if(plan.Files.Any(file=>file.Desired is null))report.AppendLine("\nУстаревшие настройки выбранного назначения заменены настройками источника; настройки остальных проектов сохранены.");
        report.AppendLine("\nСами базы, дистрибутивы, образы Docker, история и незавершённые операции не дублируются. Общие подключения и ресурсы сохраняются. Значения переменных и секретов в отчёт не включены.");
        return report.ToString();
    }
}
