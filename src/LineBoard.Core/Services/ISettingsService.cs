using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

public interface ISettingsService
{
    KdsSettings Current { get; }
    void Save();
    void Reload();

    /// <summary>
    /// True when these settings belong to another machine and cannot be edited here - the
    /// browser board mirrors the Windows KDS's settings, so its Settings button is disabled.
    /// </summary>
    bool IsReadOnly => false;
}
