using Mikoto.Translators.Interfaces;

namespace Mikoto.Core.Models.Setting;

public class ApiConfigDefinition
{
    public string? Introduce { get; set; }
    // 通用字段
    public ApiFieldDefinition? AccessKey { get; set; }
    public ApiFieldDefinition? SecretKey { get; set; }
    public ApiFieldDefinition? Region { get; set; }
    public ApiFieldDefinition? Endpoint { get; set; }
    public ApiFieldDefinition? Model { get; set; }

    // 相关链接
    public Uri? ApplyUrl { get; set; }
    public Uri? DocUrl { get; set; }
    public Uri? BillingUrl { get; set; }
    public Uri? LangCodeUrl { get; set; }

    // 翻译器工厂方法
    public required Func<ITranslator> ConstructeTranslator { get; set; }
    public required Action<ApiConfigDefinition> SaveConfig { get; set; }
}
