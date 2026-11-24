using Android.App;
using Android.Media;
using LineBoard.Core.Services;

namespace LineBoard.Android;

public sealed class AndroidChimeService : IChimeService
{
    public void PlayArrival()
    {
        try
        {
            var uri = RingtoneManager.GetDefaultUri(RingtoneType.Notification);
            if (uri is null) return;
            var ringtone = RingtoneManager.GetRingtone(Application.Context, uri);
            ringtone?.Play();
        }
        catch { } // the chime is best-effort; a missing or failing ringtone must never affect the board
    }
}
