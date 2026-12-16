using Overseer.Server.Channels;
using Overseer.Server.Data;
using Overseer.Server.Models;

namespace Overseer.Server.Settings
{
  public class ConfigurationManager(
    IDataContext context,
    IRestartMonitoringChannel restartMonitoringChannel
  ) : IConfigurationManager
  {
    readonly IValueStore _valueStore = context.ValueStore();
    readonly IRepository<CertificateDetails> _certificateExclusions = context.Repository<CertificateDetails>();

    public ApplicationSettings GetApplicationSettings()
    {
      return _valueStore.GetOrPut(() => new ApplicationSettings());
    }

    public async Task<ApplicationSettings> UpdateApplicationSettings(ApplicationSettings settings)
    {
      _valueStore.Put(settings);
      await restartMonitoringChannel.Dispatch();

      return GetApplicationSettings();
    }

    public Task<CertificateDetails> AddCertificateExclusion(CertificateDetails certificate)
    {
      _certificateExclusions.Create(certificate);
      return Task.FromResult(certificate);
    }

    public IEnumerable<CertificateDetails> GetExcludedCertificates()
    {
      return _certificateExclusions.GetAll();
    }

    public ApplicationInfo GetApplicationInfo()
    {
      return ApplicationInfo.Instance;
    }
  }
}
