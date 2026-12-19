using Foundation;
using Microsoft.Extensions.DependencyInjection;
using ServiceDiscovery;
using Sufni.Bridge.Services;
using UIKit;

namespace Sufni.Bridge.iOS
{
    // iOS 26 and later require UIScene lifecycle adoption. UIKit delivers foreground and
    // open-URL callbacks to this scene delegate instead of the application delegate, so both
    // features live here. Avalonia still builds its UIWindow in AvaloniaAppDelegate, and this
    // delegate attaches that window to the scene.
    [Register("SceneDelegate")]
    public class SceneDelegate : UIResponder, IUIWindowSceneDelegate
    {
        [Export("window")]
        public UIWindow? Window { get; set; }

        [Export("scene:willConnectToSession:options:")]
        public void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions options)
        {
            if (scene is not UIWindowScene windowScene)
                return;

            var window = (UIApplication.SharedApplication.Delegate as AppDelegate)?.Window;
            if (window is null)
                return;

            window.WindowScene = windowScene;
            Window = window;
            window.MakeKeyAndVisible();

            // UrlContexts is null when the scene connects without any URL to open.
            foreach (var context in options.UrlContexts ?? [])
            {
                AppDelegate.HandleIncomingUrl(context.Url);
            }
        }

        [Export("sceneWillEnterForeground:")]
        public void WillEnterForeground(UIScene scene)
        {
            var serviceDiscovery = App.Current?.Services?.GetService<IServiceDiscovery>();
            serviceDiscovery?.StartBrowse(ITelemetryDataStoreService.ServiceType);
        }

        [Export("scene:openURLContexts:")]
        public void OpenUrlContexts(UIScene scene, NSSet<UIOpenUrlContext> urlContexts)
        {
            if (urlContexts is null)
                return;

            foreach (var context in urlContexts)
            {
                AppDelegate.HandleIncomingUrl(context.Url);
            }
        }
    }
}
