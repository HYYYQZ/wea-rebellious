using System;
using System.Collections.Generic;
using System.Linq;

namespace Wea.Core {
 public static class DeviceInitializationGuard {
  public static void RequireCurrentConnection(IList<AdbDevice> discovered,string transport,string transportId) {
   if(discovered==null||String.IsNullOrWhiteSpace(transport)||String.IsNullOrWhiteSpace(transportId))throw new InvalidOperationException("当前设备连接尚未确认。");
   var matches=discovered.Where(d=>d!=null&&d.State=="device"&&StringComparer.Ordinal.Equals(d.Transport,transport)).ToArray();
   if(matches.Length!=1||!StringComparer.Ordinal.Equals(matches[0].TransportId,transportId))throw new InvalidOperationException("设备连接已变化或不唯一，请重新选择。");
  }
 }
 public sealed class DeviceInitializationRetry {
  private Guid id; private string transport; private string transportId;
  public void Remember(Guid deviceId,string currentTransport,string currentId) { if(deviceId==Guid.Empty)throw new ArgumentException("deviceId"); id=deviceId;transport=currentTransport;transportId=currentId; }
  public Guid ForConnection(string currentTransport,string currentId) => !String.IsNullOrEmpty(currentId)&&StringComparer.Ordinal.Equals(transport,currentTransport)&&StringComparer.Ordinal.Equals(transportId,currentId)?id:Guid.Empty;
  public void Clear() { id=Guid.Empty;transport=null;transportId=null; }
 }
}
