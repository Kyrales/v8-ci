using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class RegistryPullView : UserControl
{
    internal readonly TextBox Address=new();
    internal readonly TextBox Username=new();
    internal readonly PasswordBox Password=new();
    internal readonly ComboBox Repository=new(){IsEditable=true};
    internal readonly ComboBox TagSelector=new(){IsEditable=true};
    internal readonly TextBlock Status=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,8)};
    private readonly TextBlock authentication=new(){Text="Сохранённый вход на сервере используется автоматически. Можно выполнить вход заново.",TextWrapping=TextWrapping.Wrap,Margin=new(0,6,0,10)};
    internal readonly Button SignIn=new(){Content="Войти",HorizontalAlignment=HorizontalAlignment.Left};
    internal readonly Button Pull=new(){Content="Получить образ"};
    private readonly Func<string,CancellationToken,Task<IReadOnlyList<string>>> listRepositories;
    private readonly Func<string,string,CancellationToken,Task<IReadOnlyList<string>>> listTags;
    private readonly Func<string,string,string,CancellationToken,Task> login;
    private readonly bool local;
    private readonly CancellationTokenSource lifetime;
    private readonly Func<string,Task> pull;
    private bool loadingCatalog,loadingTags,settingItems;
    private int catalogRequest,tagsRequest,catalogRevision=-1;
    private string? tagsKey;
    private int revision;
    private readonly RegistryLoginHistory? history;
    private readonly string? connectionKey;

    internal RegistryPullView(IServerSsh ssh,ServerProfile profile,CancellationToken ct,Func<string,Task> pull,Func<Task> back,
        RegistryLoginHistory? history=null,string? connectionKey=null)
        : this(ServerImageTarget.Registry(profile),profile.WorkingImage,ct,pull,back,
            (host,token)=>new ServerRegistry(ssh,host,profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage).ListRepositoriesAsync(token),
            (host,repository,token)=>new ServerRegistry(ssh,host,profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage).ListTagsAsync(repository,token),
            (host,user,password,token)=>new ServerRegistry(ssh,host,profile.WorkingImage,profile.DockerConfigPath,profile.RollbackImage).LoginAsync(user,password,token),false,history,connectionKey) { }

    internal RegistryPullView(string host,string? workingImage,CancellationToken ct,Func<string,Task> pull,Func<Task> back,
        Func<string,CancellationToken,Task<IReadOnlyList<string>>> listRepositories,
        Func<string,string,CancellationToken,Task<IReadOnlyList<string>>> listTags,
        Func<string,string,string,CancellationToken,Task> login,bool local=true,
        RegistryLoginHistory? history=null,string? connectionKey=null)
    {
        this.history=history;this.connectionKey=connectionKey;
        var saved=connectionKey is null?null:history?.List(connectionKey).FirstOrDefault();
        if(saved is not null)host=saved.Host;
        this.pull=pull;this.listRepositories=listRepositories;this.listTags=listTags;this.login=login;this.local=local;
        if(local)authentication.Text="Используется локальный вход Docker Desktop. Можно выполнить вход заново.";
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var panel=new StackPanel();Content=panel;
        Address.Text=host=="local"?"":host;
        Username.Text=saved?.Username??"";
        Add(panel,"Адрес registry",Address);
        Add(panel,"Логин",Username);Add(panel,"Пароль или токен",Password);panel.Children.Add(SignIn);
        panel.Children.Add(authentication);
        Add(panel,"Образ",Repository);Add(panel,"Тег",TagSelector);panel.Children.Add(Status);
        var actions=new WrapPanel();actions.Children.Add(Pull);
        var cancel=new Button {Content="Назад",Margin=new(8,0,0,0)};actions.Children.Add(cancel);panel.Children.Add(actions);
        AutomationProperties.SetName(SignIn,"Войти в registry");
        AutomationProperties.SetName(Pull,local?"Получить образ на текущий ПК":"Получить образ на сервер");
        if(workingImage is { } working && host!="local" && working.StartsWith(host+"/",StringComparison.OrdinalIgnoreCase))
        {
            var name=working[(host.Length+1)..];var separator=name.IndexOf('@');
            if(separator<0) separator=name.LastIndexOf(':');
            Repository.Text=separator<0?name:name[..separator];TagSelector.Text=separator<0?"latest":name[(separator+1)..];
            if(name.Contains('@') && Repository.Text.LastIndexOf(':') is var tagColon && tagColon>=0)
                Repository.Text=Repository.Text[..tagColon];
        }
        Address.TextChanged+=(_,_)=>
        {
            ++revision;Repository.ItemsSource=null;TagSelector.ItemsSource=null;Password.Clear();
            if(connectionKey is not null)
            {
                var address=Address.Text.Trim().TrimEnd('/');
                Username.Text=history?.List(connectionKey).FirstOrDefault(entry=>entry.Host.Equals(address,StringComparison.OrdinalIgnoreCase))?.Username??"";
            }
            authentication.Text=local?"Используется локальный вход Docker Desktop. Можно выполнить вход заново.":"Сохранённый вход на сервере используется автоматически. Можно выполнить вход заново.";
            Status.Text="";
        };
        Address.LostKeyboardFocus+=async(_,_)=>await LoadCatalogAsync();
        Repository.DropDownOpened+=async(_,_)=>await LoadCatalogAsync();
        TagSelector.DropDownOpened+=async(_,_)=>await LoadTagsAsync();
        Repository.SelectionChanged+=async(_,_)=>
        {
            if(settingItems) return;
            await Dispatcher.InvokeAsync(async()=>{TagSelector.ItemsSource=null;TagSelector.Text="";await LoadTagsAsync();});
        };
        Repository.LostKeyboardFocus+=async(_,_)=>await LoadTagsAsync();
        SignIn.Click+=async(_,_)=>await LoginAsync();
        Pull.Click+=async(_,_)=>await PullAsync();
        cancel.Click+=async(_,_)=>
        {
            try {await back();}
            catch(Exception error) when(Expected(error)){if(!lifetime.IsCancellationRequested)Status.Text=error.Message;}
        };
        Unloaded+=(_,_)=>{++revision;lifetime.Cancel();lifetime.Dispose();};
    }

    internal async Task InitializeAsync(){await LoadCatalogAsync();if(Repository.Text.Length>0)await LoadTagsAsync();}
    internal async Task LoginAsync()
    {
        var version=++revision;
        IsEnabled=false;
        try
        {
            await login(CurrentHost(),Username.Text.Trim(),Password.Password,lifetime.Token);
            Password.Clear();if(!Current(version))return;
            try {if(connectionKey is not null)history?.Remember(connectionKey,CurrentHost(),Username.Text.Trim());}
            catch(Exception error) when(error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                authentication.Text="Вход выполнен, но адрес и логин не удалось запомнить. Проверьте доступ к пользовательским настройкам.";
                await LoadCatalogAsync();return;
            }
            authentication.Text="Вход выполнен: "+Username.Text.Trim()+".";
            await LoadCatalogAsync();if(Repository.Text.Length>0)await LoadTagsAsync();
        }
        catch(Exception error) when(Expected(error)){if(Current(version))Status.Text=error.Message;}
        finally {IsEnabled=true;}
    }

    internal async Task LoadCatalogAsync()
    {
        if((loadingCatalog && catalogRevision==revision) || string.IsNullOrWhiteSpace(Address.Text))return;
        var version=revision;var request=++catalogRequest;catalogRevision=version;loadingCatalog=true;
        try
        {
            var values=await listRepositories(CurrentHost(),lifetime.Token);
            if(!Current(version) || request!=catalogRequest)return;
            var previous=Repository.Text;settingItems=true;
            try {Repository.ItemsSource=values;Repository.Text=previous;} finally {settingItems=false;}
            Status.Text=values.Count==0?"Каталог пуст. Можно указать имя образа вручную.":"Выберите образ или укажите его имя.";
        }
        catch(Exception error) when(Expected(error))
        {
            if(Current(version))Status.Text=error is ServerRegistryException {HttpStatus:401 or 403}?
                "Для доступа к каталогу выполните вход. Если каталог закрыт для вашей учётной записи, укажите имя образа вручную.":
                error is ServerRegistryException {HttpStatus:404}?"Каталог недоступен. Укажите имя образа вручную.":error.Message;
        }
        finally {if(request==catalogRequest)loadingCatalog=false;}
    }

    internal async Task LoadTagsAsync()
    {
        if(string.IsNullOrWhiteSpace(Address.Text) || string.IsNullOrWhiteSpace(Repository.Text))return;
        var version=revision;var repository=Repository.Text.Trim();var key=version+":"+repository;
        if(loadingTags && tagsKey==key)return;
        var request=++tagsRequest;tagsKey=key;loadingTags=true;
        try
        {
            var values=await listTags(CurrentHost(),repository,lifetime.Token);
            if(!Current(version) || request!=tagsRequest || Repository.Text.Trim()!=repository)return;
            var previous=TagSelector.Text;TagSelector.ItemsSource=values;
            TagSelector.Text=previous.Length>0?previous:values.Contains("latest",StringComparer.Ordinal)?"latest":values.FirstOrDefault()??"";
        }
        catch(Exception error) when(Expected(error))
        {
            if(Current(version) && Repository.Text.Trim()==repository)Status.Text=error is ServerRegistryException {HttpStatus:401 or 403}
                ?"Для получения списка тегов выполните вход и проверьте доступ к образу.":error.Message;
        }
        finally {if(request==tagsRequest)loadingTags=false;}
    }
    private async Task PullAsync()
    {
        IsEnabled=false;
        try
        {
            var host=CurrentHost();var tag=TagSelector.Text.Trim();
            if(Repository.Text.Trim().Length==0 || tag.Length==0)throw new ArgumentException("Выберите образ и тег.");
            await pull(host+"/"+Repository.Text.Trim()+(tag.StartsWith("sha256:",StringComparison.Ordinal)?"@":":")+tag);
        }
        catch(Exception error) when(Expected(error)){if(!lifetime.IsCancellationRequested)Status.Text=error.Message;}
        finally {IsEnabled=true;}
    }
    private string CurrentHost()
    {
        var host=ServerImageTarget.NormalizeRegistry(Address.Text);
        if(host=="local")throw new ArgumentException("Для получения образа укажите адрес registry вместо local.");
        return host;
    }
    private bool Current(int version)=>version==revision && !lifetime.IsCancellationRequested;
    private static bool Expected(Exception error)=>error is ArgumentException or InvalidOperationException or System.IO.IOException or
        OperationCanceledException or TimeoutException or Renci.SshNet.Common.SshException or UnauthorizedAccessException or
        System.Net.Http.HttpRequestException or System.Text.Json.JsonException;
    private static void Add(Panel panel,string label,Control control)
    {
        panel.Children.Add(new TextBlock {Text=label,Margin=new(0,8,0,4)});
        AutomationProperties.SetName(control,label);panel.Children.Add(control);
    }
}
