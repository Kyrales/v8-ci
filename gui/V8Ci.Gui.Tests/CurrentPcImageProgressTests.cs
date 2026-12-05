using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class CurrentPcImageProgressTests
{
    [Fact]
    public void VerifiedDeliveryWithCleanupWarningKeepsSuccessfulStatus()
    {
        Sta.Run(()=>
        {
            var session=new LocalImageBuildSession("local/project:tag") {ServerTarget=new(),
                DeliveryResult=new(Guid.NewGuid(),"succeeded","complete","local/project:tag",null,null,null,null,"",true),
                DeliveryWarning="Образ доставлен. Предупреждение: очистка не завершена."};
            var result=new LocalImageBuildResult(null,session.Reference,true,false,null,TimeSpan.Zero){Application=new(true,false,"Готово")};
            session.Finish(result);
            Assert.True(session.Successful);
            var view=new RemoteImageBuildProgressView(session.Reference,local:true,transfer:true);
            view.LocalResult(new("complete",""),result,session.Successful,session.DeliveryWarning,session.DeliveryUncertain);
            var texts=CurrentPcServersViewTests.Walk(view).OfType<TextBlock>().Select(value=>value.Text).ToArray();
            Assert.Contains("CI-образ готов",texts);Assert.Contains(session.DeliveryWarning,texts);
            Assert.DoesNotContain("Результат операции требует проверки",texts);
        });
    }
    [Fact]
    public void FailedPreparationDoesNotMarkBuildAndVerificationAsCompleted()
    {
        Sta.Run(()=>
        {
            var view=new RemoteImageBuildProgressView("local/project:tag",local:true);
            view.LocalProgress(new("prepare","Подготовка v8-runner"));
            view.LocalResult(new("prepare",""),new(null,"local/project:tag",false,false,"GitHub limit",TimeSpan.FromSeconds(9)));
            var texts=CurrentPcServersViewTests.Walk(view).OfType<TextBlock>().Select(value=>value.Text).ToArray();
            Assert.Contains("! Подготовка контекста и v8-runner",texts);
            Assert.Contains("○ Сборка Docker-образа",texts);
            Assert.Contains("○ Проверка и применение",texts);
        });
    }
    [Theory]
    [InlineData("validate",0)]
    [InlineData("prepare",1)]
    [InlineData("build",2)]
    [InlineData("verify",3)]
    public void FailureKeepsTheActualStageAndStopsProgress(string stage,int index)
    {
        Sta.Run(()=>
        {
            var view=new RemoteImageBuildProgressView("local/project:tag",local:true);
            view.LocalResult(new(stage,""),new(null,"local/project:tag",false,false,"failure",TimeSpan.FromSeconds(9)));
            var stages=CurrentPcServersViewTests.Walk(view).OfType<TextBlock>().Select(value=>value.Text)
                .Where(text=>text.StartsWith("✓ ")||text.StartsWith("! ")||text.StartsWith("○ ")).ToArray();
            Assert.Equal(4,stages.Length);
            for(var i=0;i<stages.Length;i++)Assert.StartsWith(i<index?"✓ ":i==index?"! ":"○ ",stages[i]);
            Assert.False(CurrentPcServersViewTests.Walk(view).OfType<ProgressBar>().Single().IsIndeterminate);
        });
    }
    [Fact]
    public void LocalProgressHasNoTransferAndKnownBytesOnlyShowPercentage()
    {
        Sta.Run(() =>
        {
            var view = new RemoteImageBuildProgressView("local/project:8.5.4.2072_no-edt_dt", local: true);
            view.LocalProgress(new("prepare", "Загрузка v8-runner", 25, 100));
            var texts = CurrentPcServersViewTests.Walk(view).OfType<TextBlock>().Select(value => value.Text).ToArray();
            Assert.DoesNotContain(texts, text => text.Contains("сервер", StringComparison.OrdinalIgnoreCase) || text.Contains("Передача"));
            var meter = CurrentPcServersViewTests.Walk(view).OfType<ProgressBar>().Single();
            Assert.False(meter.IsIndeterminate); Assert.Equal(25, meter.Value);
            view.LocalProgress(new("build", "Сборка Docker-образа"));
            Assert.True(meter.IsIndeterminate);
            view.Update("complete", "", "succeeded", true);
            view.Elapsed(TimeSpan.FromSeconds(125), true);
            Assert.Equal(100, meter.Value);
            Assert.Contains(CurrentPcServersViewTests.Walk(view).OfType<TextBlock>(), text => text.Text == "Всего: 00:02:05");
        });
    }
}
