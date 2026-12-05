namespace V8Ci.Gui.Servers;

public enum RegistryPublicationStatus { Published, Warning, Unconfirmed }

public sealed record RegistryPublicationResult(RegistryPublicationStatus Status,string? Digest=null,string? Warning=null)
{
    public string Message => Status==RegistryPublicationStatus.Published
        ?"Образ отправлен в registry."
        :Warning??"Публикация не подтверждена. Собранный образ сохранён.";
}
