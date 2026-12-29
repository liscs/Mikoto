using CommunityToolkit.Mvvm.ComponentModel;
using Mikoto.Core.Models.Setting;
using Mikoto.Translators.Interfaces;

namespace Mikoto.Core.ViewModels.TranslatorSetting;

public partial class CommonTranslatorSettingsViewModel(ApiConfigDefinition def) : ObservableObject
{
    public ApiConfigDefinition Definition { get; } = def;

    public bool AccessKeyVisible => Definition.AccessKey != null;
    public bool SecretKeyVisible => Definition.SecretKey != null;
    public bool RegionVisible => Definition.Region != null;
    public bool EndpointVisible => Definition.Endpoint != null;
    public bool ModelVisible => Definition.Model != null;


    // 创建翻译器实例
    public ITranslator? CreateTranslatorInstance()
    {
        return Definition.ConstructeTranslator();
    }


    public bool LangCodeVisible => Definition.LangCodeUrl != null;


    public bool DocVisible => Definition.DocUrl != null;


    public bool BillVisible => Definition.BillingUrl != null;

    public bool DescriptionVisible => Definition.Introduce != null;

    public bool ApplyVisible => Definition.ApplyUrl != null;

}
