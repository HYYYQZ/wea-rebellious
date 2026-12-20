using System;
using System.Collections.Generic;

namespace Wea.Core {
 // One session-scoped selection shared by the device and port-mapping pages.
 // A selection is never restored from model or transport address alone.
 public sealed class DeviceConnectionSelection {
  readonly object gate=new object();
  readonly List<AdbDevice> online=new List<AdbDevice>();
  string selectedTransport;
  string selectedTransportId;
  long selectionVersion;
  internal long Version {get{lock(gate){return selectionVersion;}}}

  public IList<AdbDevice> GetOnlineDevices(){lock(gate){var copy=new List<AdbDevice>();foreach(var d in online)copy.Add(Clone(d));return copy;}}
  public AdbDevice SelectedDevice {get{lock(gate){return SelectedLocked();}}}
  internal AdbDevice GetSelectedIfVersion(long expectedVersion){lock(gate){return selectionVersion==expectedVersion?SelectedLocked():null;}}
  AdbDevice SelectedLocked(){if(selectedTransport==null)return null;foreach(var d in online)if(d.Transport==selectedTransport&&d.TransportId==selectedTransportId)return Clone(d);return null;}

  public void Update(IList<AdbDevice> discovered, bool allowSingletonSelection=true){
   var next=new List<AdbDevice>();if(discovered!=null)foreach(var d in discovered)if(d!=null&&d.State=="device"&&!String.IsNullOrWhiteSpace(d.Transport))next.Add(Clone(d));
   lock(gate){string previousTransport=selectedTransport,previousId=selectedTransportId;online.Clear();online.AddRange(next);selectedTransport=null;selectedTransportId=null;
    if(previousTransport!=null&&!String.IsNullOrWhiteSpace(previousId)){int matches=0;AdbDevice match=null;foreach(var d in online)if(d.Transport==previousTransport&&d.TransportId==previousId){matches++;match=d;}if(matches==1){selectedTransport=match.Transport;selectedTransportId=match.TransportId;}}
    if(allowSingletonSelection&&selectedTransport==null&&previousTransport==null&&online.Count==1){selectedTransport=online[0].Transport;selectedTransportId=online[0].TransportId;}
    if(selectedTransport!=previousTransport||selectedTransportId!=previousId)selectionVersion++;
   }
  }

  public bool Select(string transport,string transportId){lock(gate){AdbDevice match=null;int count=0;foreach(var d in online)if(d.Transport==transport&&d.TransportId==transportId){match=d;count++;}if(count!=1)return false;if(selectedTransport!=match.Transport||selectedTransportId!=match.TransportId)selectionVersion++;selectedTransport=match.Transport;selectedTransportId=match.TransportId;return true;}}
  public void Clear(){lock(gate){online.Clear();if(selectedTransport!=null)selectionVersion++;selectedTransport=null;selectedTransportId=null;}}

  // This is a candidate for existing authenticated recovery, never a confirmed
  // binding. The stored serial is a discovery hint, not authentication.
  internal static AdbDevice FindUsbResumeCandidate(IList<AdbDevice> discovered,string rememberedSerial,string usbTransportId){
   if(discovered==null||String.IsNullOrWhiteSpace(rememberedSerial)||String.IsNullOrWhiteSpace(usbTransportId))return null;
   AdbDevice match=null;
   foreach(var d in discovered){
    if(d==null)continue;
    bool sameSerial=StringComparer.Ordinal.Equals(d.Transport,rememberedSerial);
    bool sameId=StringComparer.Ordinal.Equals(d.TransportId,usbTransportId);
    if(!sameSerial&&!sameId)continue;
    if(match!=null||!sameSerial||!sameId||d.State!="device")return null;
    match=d;
   }
   return match==null?null:Clone(match);
  }
  internal static bool IsExactNetworkEndpoint(string value)=>value!=null && value.Contains(':') &&
    System.Net.IPEndPoint.TryParse(value,out var endpoint) && endpoint.Port>0;
  // An explicitly chosen TCP endpoint is only a candidate. MQTT authenticates it.
  internal static AdbDevice FindNetworkResumeCandidate(IList<AdbDevice> inventory,string transport,string epoch){
   if(inventory==null||String.IsNullOrEmpty(epoch)||!IsExactNetworkEndpoint(transport))return null;
   AdbDevice match=null;
   foreach(var d in inventory){
    if(d==null)continue;
    bool sameEndpoint=StringComparer.Ordinal.Equals(d.Transport,transport);
    bool sameEpoch=StringComparer.Ordinal.Equals(d.TransportId,epoch);
    if(!sameEndpoint&&!sameEpoch)continue;
    if(match!=null||!sameEndpoint||!sameEpoch||d.State!="device")return null;
    match=d;
   }
   return match==null?null:Clone(match);
  }
  static AdbDevice Clone(AdbDevice value){return new AdbDevice{Transport=value.Transport,TransportId=value.TransportId,State=value.State,Model=value.Model};}
 }
}
