using Wea.Notification.Ipc;
namespace Wea.App {
 // Only a read-only observation. A same-named SCM service is not yet trusted.
 public interface IBridgeServiceStatusSource { ServiceObservation Query(); }
 public sealed class WindowsBridgeServiceStatusSource : IBridgeServiceStatusSource {
  public ServiceObservation Query(){return WindowsServiceObservation.Query("WeaNotificationBridge");}
 }
}
