using System.Threading.Tasks;

namespace Vkm.Device.WindowsMedia
{
    internal interface IWindowsMediaSessionAdapter
    {
        event System.EventHandler Changed;

        Task<WindowsMediaSessionSnapshot> GetCurrentAsync();

        void Start();

        void Stop();
    }
}