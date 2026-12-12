using System.Threading.Tasks;

namespace KiteConnectSample.Helpers
{
    public static class ZerodhaAccessTokenReceiver
    {
        public static async Task<string> GetAccessToken()
        {
            var service = new KiteService();
            await service.InitSessionAsync();
            return AppConfig.AccessToken;
        }
    }
}
