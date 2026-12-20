using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Wea.Core {
 public enum PortMappingDirection { Forward=0, Reverse=1 }
 // Present means the ADB mapping entry was read back exactly. It does not
 // prove the destination service is reachable; desired state and deletion
 // ownership remain independent properties on PortMappingRule.
 public enum PortMappingActualState { Disabled=0, WaitingForDevice=1, Present=2, Conflict=3, Failed=4 }

 public sealed class PortMappingDeviceProfile {
  public Guid DeviceId { get; private set; }
  public string Name { get; private set; }
  public PortMappingDeviceProfile(Guid deviceId,string name) {
   if(deviceId==Guid.Empty)throw new ArgumentException("Device identity required",nameof(deviceId));
   DeviceId=deviceId;Name=ValidateName(name);
  }
  internal static string ValidateName(string value) {
   if(value==null)throw new ArgumentNullException(nameof(value));string name=value.Trim();
   if(name.Length<1||name.Length>64)throw new ArgumentException("Name must contain 1 to 64 characters",nameof(value));
   foreach(char c in name)if(Char.IsControl(c))throw new ArgumentException("Name contains control characters",nameof(value));
   return name;
  }
  public override string ToString(){return Name+" · "+DeviceId.ToString("N").Substring(0,8);}
 }

 public sealed class PortMappingRule {
  public Guid Id { get; private set; }
  public Guid DeviceId { get; private set; }
  public string Name { get; private set; }
  public PortMappingDirection Direction { get; private set; }
  public int WindowsPort { get; private set; }
  public int AndroidPort { get; private set; }
  public bool DesiredEnabled { get; private set; }
  public bool IsMqttPreset { get; private set; }
  public bool IsOwnedByWea { get; private set; }
  public PortMappingRule(Guid id,Guid deviceId,string name,PortMappingDirection direction,int windowsPort,int androidPort,bool desiredEnabled)
   : this(id,deviceId,name,direction,windowsPort,androidPort,desiredEnabled,false,false) {}
  internal PortMappingRule(Guid id,Guid deviceId,string name,PortMappingDirection direction,int windowsPort,int androidPort,bool desiredEnabled,bool isMqttPreset,bool isOwnedByWea) {
   if(id==Guid.Empty)throw new ArgumentException("Rule identity required",nameof(id));
   if(deviceId==Guid.Empty)throw new ArgumentException("Confirmed logical device identity required",nameof(deviceId));
   if(direction!=PortMappingDirection.Forward&&direction!=PortMappingDirection.Reverse)throw new ArgumentOutOfRangeException(nameof(direction));
   ValidatePort(windowsPort,nameof(windowsPort));ValidatePort(androidPort,nameof(androidPort));
   Id=id;DeviceId=deviceId;Name=PortMappingDeviceProfile.ValidateName(name);Direction=direction;WindowsPort=windowsPort;AndroidPort=androidPort;DesiredEnabled=desiredEnabled;IsMqttPreset=isMqttPreset;IsOwnedByWea=isOwnedByWea;
  }
  public static PortMappingRule Create(string name,Guid deviceId,PortMappingDirection direction,int windowsPort,int androidPort) {
   return new PortMappingRule(Guid.NewGuid(),deviceId,name,direction,windowsPort,androidPort,false,false,false);
  }
   public static PortMappingRule CreateMqttPreset(Guid deviceId,int windowsPort=MqttPortDefaults.WindowsPort,bool pairedDesktop=false) {
    return new PortMappingRule(Guid.NewGuid(),deviceId,"MQTT 公共总线",PortMappingDirection.Reverse,windowsPort,pairedDesktop?MqttPortDefaults.PairedDesktopAndroidPort:MqttPortDefaults.AndroidPort,false,true,false);
  }
  public PortMappingRule WithDesiredEnabled(bool enabled){return new PortMappingRule(Id,DeviceId,Name,Direction,WindowsPort,AndroidPort,enabled,IsMqttPreset,IsOwnedByWea);}
  public PortMappingRule WithConfiguration(string name,PortMappingDirection direction,int windowsPort,int androidPort){if(IsMqttPreset&&(direction!=PortMappingDirection.Reverse||androidPort!=AndroidPort))throw new InvalidOperationException("The MQTT preset must remain reverse-mapped to its stable Android port");return new PortMappingRule(Id,DeviceId,name,direction,windowsPort,androidPort,DesiredEnabled,IsMqttPreset,IsOwnedByWea);}
  internal PortMappingRule WithOwnership(bool owned){return new PortMappingRule(Id,DeviceId,Name,Direction,WindowsPort,AndroidPort,DesiredEnabled,IsMqttPreset,owned);}
  internal static void ValidatePort(int port,string parameter){if(port<1||port>65535)throw new ArgumentOutOfRangeException(parameter,"TCP port must be between 1 and 65535");}
 }

 public sealed class PortMappingConfiguration {
  readonly List<PortMappingDeviceProfile> devices;readonly List<PortMappingRule> rules;
  public IList<PortMappingDeviceProfile> Devices {get{return new List<PortMappingDeviceProfile>(devices);}}
  public IList<PortMappingRule> Rules {get{return new List<PortMappingRule>(rules);}}
  public PortMappingConfiguration(IList<PortMappingDeviceProfile> deviceProfiles,IList<PortMappingRule> mappingRules) {
   if(deviceProfiles==null)throw new ArgumentNullException(nameof(deviceProfiles));if(mappingRules==null)throw new ArgumentNullException(nameof(mappingRules));
   devices=new List<PortMappingDeviceProfile>(deviceProfiles);rules=new List<PortMappingRule>(mappingRules);
  }
 }

 public sealed class PortMappingDevice {
  public Guid DeviceId {get;private set;}
  public string Transport {get;private set;}
  public PortMappingDevice(Guid deviceId,string transport) {
   if(deviceId==Guid.Empty)throw new ArgumentException("Logical device identity required",nameof(deviceId));
   ValidateTransport(transport);DeviceId=deviceId;Transport=transport;
  }
  internal static void ValidateTransport(string value) {
   if(String.IsNullOrWhiteSpace(value)||value.Length>512||value.StartsWith("-",StringComparison.Ordinal))throw new ArgumentException("Invalid ADB transport",nameof(value));
   foreach(char c in value)if(Char.IsControl(c)||Char.IsWhiteSpace(c))throw new ArgumentException("Invalid ADB transport",nameof(value));
  }
 }

 public sealed class AdbPortMappingEntry {
  public string Transport {get;private set;}
  public string LocalEndpoint {get;private set;}
  public string RemoteEndpoint {get;private set;}
  public AdbPortMappingEntry(string transport,string localEndpoint,string remoteEndpoint) {
   PortMappingDevice.ValidateTransport(transport);Transport=transport;LocalEndpoint=ValidateEndpoint(localEndpoint);RemoteEndpoint=ValidateEndpoint(remoteEndpoint);
  }
  static string ValidateEndpoint(string value) {
   if(String.IsNullOrWhiteSpace(value)||value.Length>255)throw new ArgumentException("Invalid ADB mapping endpoint");
   foreach(char c in value)if(Char.IsControl(c)||Char.IsWhiteSpace(c))throw new ArgumentException("Invalid ADB mapping endpoint");
   return value;
  }
 }

 public sealed class PortMappingStatus {
  public Guid RuleId {get;private set;}
  public PortMappingActualState State {get;private set;}
  public string Message {get;private set;}
  public PortMappingStatus(Guid ruleId,PortMappingActualState state,string message){RuleId=ruleId;State=state;Message=message??String.Empty;}
 }

 public interface IPortMappingBackend {
  IList<AdbPortMappingEntry> List(string transport,PortMappingDirection direction);
  void CreateNoRebind(string transport,PortMappingDirection direction,int windowsPort,int androidPort);
  void Remove(string transport,PortMappingDirection direction,int windowsPort,int androidPort);
 }
#if WEA_Z2R_TEST
 public interface ITestReverseBackend {
  IList<AdbPortMappingEntry> ListConfirmed(string transport,string transportId);
  void CreateConfirmed(string transportId,int windowsPort,int androidPort);
 }
#endif
 public interface IPortMappingConfigurationStore {
  PortMappingConfiguration Load();
  void Save(PortMappingConfiguration configuration);
 }

 public sealed class AdbHostPortMappingBackend : IPortMappingBackend
#if WEA_Z2R_TEST
 , ITestReverseBackend
#endif
 {
  readonly int timeoutMs;
  public AdbHostPortMappingBackend():this(5000){}
  public AdbHostPortMappingBackend(int timeout){if(timeout<100||timeout>30000)throw new ArgumentOutOfRangeException(nameof(timeout));timeoutMs=timeout;}
  public IList<AdbPortMappingEntry> List(string transport,PortMappingDirection direction){return AdbHostDiscovery.ListPortMappings(transport,direction,timeoutMs);}
  public void CreateNoRebind(string transport,PortMappingDirection direction,int windowsPort,int androidPort){AdbHostDiscovery.CreatePortMapping(transport,direction,windowsPort,androidPort,timeoutMs);}
  public void Remove(string transport,PortMappingDirection direction,int windowsPort,int androidPort){AdbHostDiscovery.RemovePortMapping(transport,direction,windowsPort,androidPort,timeoutMs);}
#if WEA_Z2R_TEST
  public IList<AdbPortMappingEntry> ListConfirmed(string transport,string transportId){return AdbHostDiscovery.WithTestReverse(s=>AdbHostDiscovery.QueryTestReverse(s,transport,transportId),timeoutMs);}
  public void CreateConfirmed(string transportId,int windowsPort,int androidPort){AdbHostDiscovery.WithTestReverse(s=>{AdbHostDiscovery.CreateTestReverse(s,transportId,windowsPort,androidPort);return true;},timeoutMs);}
#endif
 }

 public sealed class PortMappingFileStore : IPortMappingConfigurationStore {
  static readonly byte[] Magic={0x57,0x50,0x4d,0x01};
  static readonly UTF8Encoding StrictUtf8=new UTF8Encoding(false,true);
  const int MaximumDevices=128,MaximumRules=512,MaximumBytes=262144;
  readonly string path;
#if WEA_Z2R_TEST
  public PortMappingFileStore():this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WEA-Z2R-Test","port-mappings.dat")){}
#else
  public PortMappingFileStore():this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WEA","port-mappings.dat")){}
#endif
  public PortMappingFileStore(string filePath){if(String.IsNullOrWhiteSpace(filePath))throw new ArgumentException("Store path required",nameof(filePath));path=Path.GetFullPath(filePath);}
  public PortMappingConfiguration Load(){if(!File.Exists(path))return Empty();using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))return ReadSnapshot(stream);}
  public void Save(PortMappingConfiguration configuration) {
   if(configuration==null)throw new ArgumentNullException(nameof(configuration));ValidateConfiguration(configuration);
   string directory=Path.GetDirectoryName(path);Directory.CreateDirectory(directory);string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
   try{using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){WriteSnapshot(stream,configuration);stream.Flush(true);}if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);}
   finally{if(File.Exists(temporary))File.Delete(temporary);}
  }
  public static PortMappingConfiguration Empty(){return new PortMappingConfiguration(new List<PortMappingDeviceProfile>(),new List<PortMappingRule>());}
  public static void WriteSnapshot(Stream stream,PortMappingConfiguration configuration) {
   if(stream==null||!stream.CanWrite)throw new ArgumentException("Writable stream required",nameof(stream));if(configuration==null)throw new ArgumentNullException(nameof(configuration));ValidateConfiguration(configuration);
   using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)){
    writer.Write(Magic);writer.Write(configuration.Devices.Count);
    foreach(var device in configuration.Devices){writer.Write(device.DeviceId.ToByteArray());WriteString(writer,device.Name,256);}
    writer.Write(configuration.Rules.Count);
    foreach(var rule in configuration.Rules){writer.Write(rule.Id.ToByteArray());writer.Write(rule.DeviceId.ToByteArray());WriteString(writer,rule.Name,256);writer.Write((byte)rule.Direction);writer.Write(rule.WindowsPort);writer.Write(rule.AndroidPort);writer.Write(rule.DesiredEnabled);writer.Write(rule.IsMqttPreset);writer.Write(rule.IsOwnedByWea);}
    writer.Flush();
   }
  }
  public static PortMappingConfiguration ReadSnapshot(Stream stream) {
   if(stream==null||!stream.CanRead)throw new ArgumentException("Readable stream required",nameof(stream));if(stream.CanSeek&&stream.Length>MaximumBytes)throw new InvalidDataException("Port mapping store too large");
   try{using(var reader=new BinaryReader(stream,Encoding.UTF8,true)){
    byte[] magic=reader.ReadBytes(Magic.Length);if(magic.Length!=Magic.Length)throw new InvalidDataException("Truncated port mapping store");for(int i=0;i<Magic.Length;i++)if(magic[i]!=Magic[i])throw new InvalidDataException("Unsupported port mapping store version");
    int deviceCount=reader.ReadInt32();if(deviceCount<0||deviceCount>MaximumDevices)throw new InvalidDataException("Invalid device profile count");var devices=new List<PortMappingDeviceProfile>();
    for(int i=0;i<deviceCount;i++){Guid id=ReadGuid(reader);string name=ReadString(reader,256);try{devices.Add(new PortMappingDeviceProfile(id,name));}catch(Exception ex){throw new InvalidDataException("Invalid device profile",ex);}}
    int ruleCount=reader.ReadInt32();if(ruleCount<0||ruleCount>MaximumRules)throw new InvalidDataException("Invalid port mapping count");var rules=new List<PortMappingRule>();
    for(int i=0;i<ruleCount;i++){Guid id=ReadGuid(reader),deviceId=ReadGuid(reader);string name=ReadString(reader,256);int rawDirection=reader.ReadByte();int windowsPort=reader.ReadInt32(),androidPort=reader.ReadInt32();byte desired=reader.ReadByte(),preset=reader.ReadByte(),owned=reader.ReadByte();if(desired>1||preset>1||owned>1)throw new InvalidDataException("Invalid mapping flags");try{rules.Add(new PortMappingRule(id,deviceId,name,(PortMappingDirection)rawDirection,windowsPort,androidPort,desired==1,preset==1,owned==1));}catch(Exception ex){throw new InvalidDataException("Invalid port mapping rule",ex);}}
    if(stream.ReadByte()!=-1)throw new InvalidDataException("Unexpected trailing port mapping data");var result=new PortMappingConfiguration(devices,rules);ValidateConfiguration(result);return result;
   }}catch(EndOfStreamException ex){throw new InvalidDataException("Truncated port mapping store",ex);}catch(DecoderFallbackException ex){throw new InvalidDataException("Invalid UTF-8 in port mapping store",ex);}
  }
  static Guid ReadGuid(BinaryReader reader){byte[] bytes=reader.ReadBytes(16);if(bytes.Length!=16)throw new EndOfStreamException();return new Guid(bytes);}
  static string ReadString(BinaryReader reader,int maximumBytes){int length=reader.ReadInt32();if(length<1||length>maximumBytes)throw new InvalidDataException("Invalid string length");byte[] bytes=reader.ReadBytes(length);if(bytes.Length!=length)throw new EndOfStreamException();return StrictUtf8.GetString(bytes);}
  static void WriteString(BinaryWriter writer,string value,int maximumBytes){byte[] bytes=StrictUtf8.GetBytes(value);if(bytes.Length<1||bytes.Length>maximumBytes)throw new InvalidDataException("Invalid string length");writer.Write(bytes.Length);writer.Write(bytes);}
  internal static void ValidateConfiguration(PortMappingConfiguration configuration) {
   if(configuration==null)throw new ArgumentNullException(nameof(configuration));var devices=configuration.Devices;var rules=configuration.Rules;
   if(devices.Count>MaximumDevices||rules.Count>MaximumRules)throw new InvalidDataException("Too many port mapping entries");
   var ids=new HashSet<Guid>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var device in devices){if(device==null||!ids.Add(device.DeviceId))throw new InvalidDataException("Duplicate or invalid device profile");if(!names.Add(device.Name))throw new InvalidDataException("Duplicate device profile name");}
   var ruleIds=new HashSet<Guid>();var mqttDevices=new HashSet<Guid>();foreach(var rule in rules){if(rule==null||!ruleIds.Add(rule.Id))throw new InvalidDataException("Duplicate or invalid mapping rule");if(!ids.Contains(rule.DeviceId))throw new InvalidDataException("Mapping references an unknown logical device");if(rule.IsMqttPreset&&(rule.Direction!=PortMappingDirection.Reverse||!MqttPortDefaults.IsPresetAndroidPort(rule.AndroidPort)||!mqttDevices.Add(rule.DeviceId)))throw new InvalidDataException("Invalid or duplicate MQTT preset");}
   for(int i=0;i<rules.Count;i++)for(int j=i+1;j<rules.Count;j++)if(Conflicts(rules[i],rules[j]))throw new InvalidDataException("Conflicting port mapping rules");
  }
  internal static bool Conflicts(PortMappingRule a,PortMappingRule b) {
   // Forward binds a host-side local port; reverse binds a device-side local port.
   if(a.Direction==PortMappingDirection.Forward&&b.Direction==PortMappingDirection.Forward&&a.WindowsPort==b.WindowsPort)return true;
   return a.Direction==PortMappingDirection.Reverse&&b.Direction==PortMappingDirection.Reverse&&a.DeviceId==b.DeviceId&&a.AndroidPort==b.AndroidPort;
  }
 }

 public sealed class MqttBrokerPortLease : IDisposable {
  PortMappingManager owner;public int Port{get;private set;}
  internal MqttBrokerPortLease(PortMappingManager manager,int port){owner=manager;Port=port;}
  public void Dispose(){var current=System.Threading.Interlocked.Exchange(ref owner,null);if(current!=null)current.ReleaseMqttBrokerPortLease(Port);}
 }

 public sealed class PortMappingManager {
  readonly object gate=new object();readonly IPortMappingBackend backend;readonly IPortMappingConfigurationStore store;readonly DeviceIdentityRegistry identities=new DeviceIdentityRegistry();readonly Dictionary<string,string> transportIds=new Dictionary<string,string>(StringComparer.Ordinal);int? leasedMqttBrokerPort;
#if WEA_Z2R_TEST
  readonly Dictionary<Guid,string> testReverseOwners=new Dictionary<Guid,string>();
  bool testReverseExplicitEnable;
#endif
  List<PortMappingDeviceProfile> devices;List<PortMappingRule> rules;readonly Dictionary<Guid,PortMappingStatus> statuses=new Dictionary<Guid,PortMappingStatus>();
  public PortMappingManager(IPortMappingBackend mappingBackend,IPortMappingConfigurationStore configurationStore) {
   if(mappingBackend==null)throw new ArgumentNullException(nameof(mappingBackend));if(configurationStore==null)throw new ArgumentNullException(nameof(configurationStore));backend=mappingBackend;store=configurationStore;
   var loaded=configurationStore.Load()??PortMappingFileStore.Empty();PortMappingFileStore.ValidateConfiguration(loaded);devices=new List<PortMappingDeviceProfile>(loaded.Devices);rules=new List<PortMappingRule>(loaded.Rules);
   foreach(var device in devices)identities.RestoreDevice(device.DeviceId);
   foreach(var rule in rules)statuses[rule.Id]=InitialStatus(rule);
  }
  static PortMappingStatus InitialStatus(PortMappingRule rule){return new PortMappingStatus(rule.Id,PortMappingActualState.WaitingForDevice,rule.DesiredEnabled?"等待确认设备连接":rule.IsOwnedByWea?"待设备连接后核实并撤销自有映射":"设备未绑定；实际映射状态无法核实");}
  PortMappingConfiguration Snapshot(List<PortMappingDeviceProfile> profiles,List<PortMappingRule> mappingRules){return new PortMappingConfiguration(profiles,mappingRules);}
  public IList<PortMappingDeviceProfile> GetDeviceProfiles(){lock(gate)return new List<PortMappingDeviceProfile>(devices);}
   public IList<PortMappingRule> GetRules(){lock(gate)return new List<PortMappingRule>(rules);}
   public int GetMqttBrokerPort(){lock(gate)return ResolveMqttBrokerPort(rules);}
  static int ResolveMqttBrokerPort(IList<PortMappingRule> mappingRules){var ports=mappingRules.Where(x=>x.IsMqttPreset).Select(x=>x.WindowsPort).Distinct().ToArray();if(ports.Length==0)return MqttPortDefaults.WindowsPort;if(ports.Length>1)throw new InvalidOperationException("MQTT Reverse presets use different Windows ports. Set them to one shared port before starting the public broker.");return ports[0];}
  void EnsureMqttBrokerPortUnchanged(IList<PortMappingRule> candidate){if(leasedMqttBrokerPort.HasValue&&ResolveMqttBrokerPort(candidate)!=leasedMqttBrokerPort.Value)throw new InvalidOperationException("Stop the MQTT broker before changing the shared MQTT Reverse Windows port.");}
  public MqttBrokerPortLease AcquireMqttBrokerPortLease(){lock(gate){if(leasedMqttBrokerPort.HasValue)throw new InvalidOperationException("The shared MQTT broker port is already in use by this application.");int port=ResolveMqttBrokerPort(rules);leasedMqttBrokerPort=port;return new MqttBrokerPortLease(this,port);}}
  internal void ReleaseMqttBrokerPortLease(int port){lock(gate){if(leasedMqttBrokerPort==port)leasedMqttBrokerPort=null;}}
  public PortMappingStatus GetStatus(Guid ruleId){lock(gate){PortMappingStatus value;if(!statuses.TryGetValue(ruleId,out value))throw new KeyNotFoundException("Unknown mapping rule");return value;}}
  public PortMappingDeviceProfile CreateDeviceProfile(string name){lock(gate){if(devices.Count>=128)throw new InvalidOperationException("Device profile limit reached");var profile=new PortMappingDeviceProfile(Guid.NewGuid(),name);var candidate=new List<PortMappingDeviceProfile>(devices);candidate.Add(profile);store.Save(Snapshot(candidate,rules));devices=candidate;identities.RestoreDevice(profile.DeviceId);return profile;}}
  // Create the recovery identity and disabled MQTT rule together, before
  // delivering a configuration which the phone could save without a reply.
  internal PortMappingDeviceProfile ReserveFirstPairingProfile(Guid id,string name,bool pairedDesktop=false){
   lock(gate){
    if(devices.Count>=128||devices.Any(x=>x.DeviceId==id))throw new InvalidOperationException("Cannot reserve first-pairing identity");
    var profile=new PortMappingDeviceProfile(id,name);
    var preset=PortMappingRule.CreateMqttPreset(id,leasedMqttBrokerPort??ResolveMqttBrokerPort(rules),pairedDesktop);
    var nextDevices=new List<PortMappingDeviceProfile>(devices){profile};
    var nextRules=new List<PortMappingRule>(rules){preset};
    var snapshot=Snapshot(nextDevices,nextRules);
    PortMappingFileStore.ValidateConfiguration(snapshot);
    EnsureMqttBrokerPortUnchanged(nextRules);
    store.Save(snapshot);
    devices=nextDevices; rules=nextRules;
    identities.RestoreDevice(id); statuses[preset.Id]=InitialStatus(preset);
    return profile;
   }
  }
  public void ConfirmDeviceConnection(Guid deviceId,string transport,string transportId=null){ConfirmDeviceConnectionCore(deviceId,transport,transportId,true);}
  public void ConfirmDeviceConnectionWithoutReconcile(Guid deviceId,string transport,string transportId){ConfirmDeviceConnectionCore(deviceId,transport,transportId,false);}
  void ConfirmDeviceConnectionCore(Guid deviceId,string transport,string transportId,bool reconcile){lock(gate){if(!devices.Any(x=>x.DeviceId==deviceId))throw new KeyNotFoundException("Unknown device profile");PortMappingDevice.ValidateTransport(transport);string verifiedTransportId=ValidateTransportId(transportId);Guid current;if(identities.TryResolve(transport,out current)&&current!=deviceId)throw new InvalidOperationException("This transport is already bound to another WEA device; refresh and confirm the assignment");foreach(string prior in identities.GetTransports(deviceId)){identities.ForgetTransport(prior);transportIds.Remove(prior);}identities.BindConfirmed(transport,deviceId);transportIds[transport]=verifiedTransportId;if(reconcile){var bound=GetBoundDevicesLocked();foreach(var rule in rules.Where(rule=>rule.DeviceId==deviceId).ToArray())ReconcileOneLocked(rule,bound);}}}

  // Authentication is checked by the caller. This atomically refuses to replace
  // a manual binding (including one that appears while a recovery is running).
  internal bool TryConfirmRecoveredDeviceConnection(Guid deviceId,string transport,string transportId){
   lock(gate){
    if(GetBoundDevicesLocked().Any(b=>b.DeviceId==deviceId||StringComparer.Ordinal.Equals(b.Transport,transport)))return false;
    ConfirmDeviceConnectionCore(deviceId,transport,transportId,false);
    return true;
   }
  }

  internal bool ForgetExactConnection(Guid deviceId,string transport,string transportId){
   lock(gate){
    if(!identities.TryResolve(transport,out var owner)||owner!=deviceId||
     !transportIds.TryGetValue(transport,out var epoch)||!StringComparer.Ordinal.Equals(epoch,transportId))return false;
    identities.ForgetTransport(transport);transportIds.Remove(transport);
    return true;
   }
  }
  public void ClearSessionBindings(){lock(gate){identities.ClearTransportBindings();transportIds.Clear();ReconcileLocked(new List<PortMappingDevice>());}}
  public void RefreshSessionBindings(IList<AdbDevice> onlineDevices){lock(gate){var transports=new HashSet<string>();foreach(var device in GetBoundDevicesLocked())transports.Add(device.Transport);foreach(string transport in transports){string expected;var matches=new List<AdbDevice>();if(onlineDevices!=null)foreach(var current in onlineDevices)if(current!=null&&current.State=="device"&&current.Transport==transport)matches.Add(current);if(!transportIds.TryGetValue(transport,out expected)||String.IsNullOrWhiteSpace(expected)||matches.Count!=1||String.IsNullOrWhiteSpace(matches[0].TransportId)||matches[0].TransportId!=expected){identities.ForgetTransport(transport);transportIds.Remove(transport);}}ReconcileLocked(GetBoundDevicesLocked());}}
  static string ValidateTransportId(string value){if(String.IsNullOrWhiteSpace(value))return null;ulong parsed;if(!UInt64.TryParse(value,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out parsed)||parsed==0)throw new ArgumentException("Invalid ADB transport id",nameof(value));return parsed.ToString(System.Globalization.CultureInfo.InvariantCulture);}
  public IList<PortMappingDevice> GetBoundDevices(){lock(gate)return GetBoundDevicesLocked();}
  // Read-only resolution for delayed work such as a notification click. Unlike
  // RefreshSessionBindings this does not reconcile or mutate any ADB mapping.
  public bool TryResolveCurrentTransport(Guid deviceId,IList<AdbDevice> discovered,out string transport){
   transport=null;if(deviceId==Guid.Empty||discovered==null)return false;
   lock(gate){
    if(!devices.Any(x=>x.DeviceId==deviceId))return false;
    var bindings=GetBoundDevicesLocked().Where(x=>x.DeviceId==deviceId).ToList();
    if(bindings.Count!=1)return false;
    var binding=bindings[0];string expectedId;
    if(!transportIds.TryGetValue(binding.Transport,out expectedId)||String.IsNullOrWhiteSpace(expectedId))return false;
    if(GetBoundDevicesLocked().Any(x=>x.DeviceId!=deviceId&&x.Transport==binding.Transport))return false;
    var matches=discovered.Where(x=>x!=null&&x.State=="device"&&x.Transport==binding.Transport&&x.TransportId==expectedId).ToList();
    if(matches.Count!=1)return false;
    transport=binding.Transport;return true;
   }
  }
  List<PortMappingDevice> GetBoundDevicesLocked(){var result=new List<PortMappingDevice>();foreach(var profile in devices)foreach(string transport in identities.GetTransports(profile.DeviceId))result.Add(new PortMappingDevice(profile.DeviceId,transport));return result;}
   public PortMappingRule EnsureMqttPreset(Guid deviceId,int? windowsPort=null){lock(gate){if(!devices.Any(x=>x.DeviceId==deviceId))throw new KeyNotFoundException("Unknown device profile");var existing=rules.FirstOrDefault(x=>x.DeviceId==deviceId&&x.IsMqttPreset);if(existing!=null)return existing;int requestedPort=windowsPort??leasedMqttBrokerPort??ResolveMqttBrokerPort(rules);var rule=PortMappingRule.CreateMqttPreset(deviceId,requestedPort);var candidate=new List<PortMappingRule>(rules);candidate.Add(rule);PortMappingFileStore.ValidateConfiguration(Snapshot(devices,candidate));EnsureMqttBrokerPortUnchanged(candidate);store.Save(Snapshot(devices,candidate));rules=candidate;statuses[rule.Id]=InitialStatus(rule);return rule;}}
  public void AddRule(PortMappingRule rule){if(rule==null)throw new ArgumentNullException(nameof(rule));lock(gate){if(!devices.Any(x=>x.DeviceId==rule.DeviceId))throw new KeyNotFoundException("Unknown device profile");if(rules.Any(x=>x.Id==rule.Id))throw new InvalidOperationException("Duplicate mapping rule identity");var candidate=new List<PortMappingRule>(rules);candidate.Add(rule);PortMappingFileStore.ValidateConfiguration(Snapshot(devices,candidate));EnsureMqttBrokerPortUnchanged(candidate);store.Save(Snapshot(devices,candidate));rules=candidate;statuses[rule.Id]=InitialStatus(rule);}}
  public bool UpdateRule(PortMappingRule updated){if(updated==null)throw new ArgumentNullException(nameof(updated));lock(gate){int index=rules.FindIndex(x=>x.Id==updated.Id);if(index<0)throw new KeyNotFoundException("Unknown mapping rule");var old=rules[index];if(old.DeviceId!=updated.DeviceId)throw new InvalidOperationException("Moving a rule to another device requires creating a new rule");if(updated.IsMqttPreset!=old.IsMqttPreset||updated.DesiredEnabled!=old.DesiredEnabled||updated.IsOwnedByWea!=old.IsOwnedByWea)throw new InvalidOperationException("Only rule configuration fields may be edited");if(old.IsMqttPreset&&(!updated.IsMqttPreset||updated.Direction!=PortMappingDirection.Reverse||updated.AndroidPort!=old.AndroidPort))throw new InvalidOperationException("The MQTT preset must keep its reverse direction and stable Android port");if(old.DesiredEnabled||old.IsOwnedByWea)throw new InvalidOperationException("Disable and safely release this WEA mapping before editing it");var candidate=new List<PortMappingRule>(rules);candidate[index]=updated;PortMappingFileStore.ValidateConfiguration(Snapshot(devices,candidate));EnsureMqttBrokerPortUnchanged(candidate);store.Save(Snapshot(devices,candidate));rules=candidate;statuses[updated.Id]=InitialStatus(updated);return true;}}
  public PortMappingStatus SetEnabled(Guid ruleId,bool enabled){lock(gate){int index=rules.FindIndex(x=>x.Id==ruleId);if(index<0)throw new KeyNotFoundException("Unknown mapping rule");var candidate=new List<PortMappingRule>(rules);candidate[index]=rules[index].WithDesiredEnabled(enabled);store.Save(Snapshot(devices,candidate));rules=candidate;return ReconcileOneLocked(candidate[index],GetBoundDevicesLocked());}}
  public PortMappingStatus EnableForConfirmedTransport(Guid ruleId,Guid deviceId,string expectedTransport,IList<AdbDevice> discovered){lock(gate){var rule=rules.FirstOrDefault(x=>x.Id==ruleId);string current;if(rule==null||rule.DeviceId!=deviceId||!rule.IsMqttPreset||!TryResolveCurrentTransport(deviceId,discovered,out current)||!StringComparer.Ordinal.Equals(current,expectedTransport))throw new InvalidOperationException("The selected device connection changed during MQTT startup; confirm it again.");
#if WEA_Z2R_TEST
  if(rule.WindowsPort!=MqttPortDefaults.WindowsPort)throw new InvalidOperationException("测试映射只允许使用测试端口。");testReverseExplicitEnable=true;try{return SetEnabled(ruleId,true);}finally{testReverseExplicitEnable=false;}
#else
  return SetEnabled(ruleId,true);
#endif
  }}
  public bool RemoveRule(Guid ruleId){lock(gate){int index=rules.FindIndex(x=>x.Id==ruleId);if(index<0)return false;var proposed=new List<PortMappingRule>(rules);proposed.RemoveAt(index);EnsureMqttBrokerPortUnchanged(proposed);if(rules[index].DesiredEnabled){var candidate=new List<PortMappingRule>(rules);candidate[index]=candidate[index].WithDesiredEnabled(false);store.Save(Snapshot(devices,candidate));rules=candidate;ReconcileOneLocked(candidate[index],GetBoundDevicesLocked());index=rules.FindIndex(x=>x.Id==ruleId);}else if(rules[index].IsOwnedByWea){ReconcileOneLocked(rules[index],GetBoundDevicesLocked());index=rules.FindIndex(x=>x.Id==ruleId);}if(rules[index].IsOwnedByWea)return false;var remaining=new List<PortMappingRule>(rules);remaining.RemoveAt(index);store.Save(Snapshot(devices,remaining));rules=remaining;statuses.Remove(ruleId);return true;}}
  public bool RemoveDeviceProfile(Guid deviceId){lock(gate){if(rules.Any(x=>x.DeviceId==deviceId))return false;var candidate=new List<PortMappingDeviceProfile>(devices);int removed=candidate.RemoveAll(x=>x.DeviceId==deviceId);if(removed==0)return false;store.Save(Snapshot(candidate,rules));foreach(string transport in identities.GetTransports(deviceId))identities.ForgetTransport(transport);identities.ForgetDevice(deviceId);devices=candidate;return true;}}
  // Drop local device registrations and their rules in one save. Never mutate ADB.
  internal bool ForgetLocalDeviceProfiles(IReadOnlySet<Guid> ids){
   if(ids==null||ids.Count==0||ids.Contains(Guid.Empty))return false;
   lock(gate){
    if(!ids.All(id=>devices.Any(profile=>profile.DeviceId==id)) ||
       rules.Any(rule=>ids.Contains(rule.DeviceId)&&rule.IsOwnedByWea&&identities.GetTransports(rule.DeviceId).Any()))return false;
    var removed=rules.Where(rule=>ids.Contains(rule.DeviceId)).ToArray();
    var nextDevices=devices.Where(profile=>!ids.Contains(profile.DeviceId)).ToList();
    var nextRules=rules.Where(rule=>!ids.Contains(rule.DeviceId)).ToList();
    EnsureMqttBrokerPortUnchanged(nextRules);
    store.Save(Snapshot(nextDevices,nextRules));
    foreach(var id in ids){
     foreach(string transport in identities.GetTransports(id).ToArray()){identities.ForgetTransport(transport);transportIds.Remove(transport);}
     identities.ForgetDevice(id);
    }
    foreach(var rule in removed)statuses.Remove(rule.Id);
    devices=nextDevices;rules=nextRules;
    return true;
   }
  }
  public void Reconcile(){lock(gate)ReconcileLocked(GetBoundDevicesLocked());}
  void ReconcileLocked(IList<PortMappingDevice> currentDevices){foreach(var rule in rules.ToArray())ReconcileOneLocked(rule,currentDevices);}
  public PortMappingStatus Reconcile(Guid ruleId,IList<PortMappingDevice> currentDevices){lock(gate){var rule=rules.FirstOrDefault(x=>x.Id==ruleId);if(rule==null)throw new KeyNotFoundException("Unknown mapping rule");return ReconcileOneLocked(rule,currentDevices);}}
  PortMappingStatus ReconcileOneLocked(PortMappingRule rule,IList<PortMappingDevice> currentDevices){
   var matches=new List<PortMappingDevice>();if(currentDevices!=null)foreach(var candidate in currentDevices)if(candidate!=null&&candidate.DeviceId==rule.DeviceId)matches.Add(candidate);
   if(matches.Count==0)return SetStatus(rule,PortMappingActualState.WaitingForDevice,rule.IsOwnedByWea&&!rule.DesiredEnabled?"待设备连接后核实并撤销 WEA 自有映射":rule.DesiredEnabled?"等待已确认设备连接":"设备未绑定；实际映射状态无法核实");
   if(matches.Count>1)return SetStatus(rule,PortMappingActualState.Conflict,"同一 WEA 设备对应多个当前连接；未猜测目标");
   var device=matches[0];string local=LocalEndpoint(rule),remote=RemoteEndpoint(rule);IList<AdbPortMappingEntry> observed;
#if WEA_Z2R_TEST
   string confirmedId=null; ITestReverseBackend testBackend=null;
   if(rule.IsMqttPreset){if(!transportIds.TryGetValue(device.Transport,out confirmedId)||String.IsNullOrWhiteSpace(confirmedId)||(testBackend=backend as ITestReverseBackend)==null)return SetStatus(rule,PortMappingActualState.Failed,"测试连接身份不可用；请重新确认设备");}
   IList<AdbPortMappingEntry> ReadCurrent()=>rule.IsMqttPreset?testBackend.ListConfirmed(device.Transport,confirmedId):ReadMappings(device.Transport,rule.Direction);
#else
   IList<AdbPortMappingEntry> ReadCurrent()=>ReadMappings(device.Transport,rule.Direction);
#endif
   try{observed=ReadCurrent();}catch(Exception){return SetStatus(rule,PortMappingActualState.Failed,"无法可靠读取 ADB 映射状态；未执行创建或清理");}
   var onLocal=observed.Where(x=>x.LocalEndpoint==local).ToList();bool exact=IsUniqueExact(onLocal,device.Transport,remote);
   if(!rule.DesiredEnabled){
#if WEA_Z2R_TEST
    if(rule.IsMqttPreset&&onLocal.Count>0&&(!testReverseOwners.TryGetValue(rule.Id,out var ownedId)||ownedId!=confirmedId))return SetStatus(rule,PortMappingActualState.Conflict,"测试映射归属不明；未删除");
    if(rule.IsMqttPreset&&onLocal.Count>0)return SetStatus(rule,PortMappingActualState.Conflict,"测试 Reverse 映射已保留，未自动删除；请按验收清单处理。");
#endif
    if(!rule.IsOwnedByWea){
     if(onLocal.Count==0)return SetStatus(rule,PortMappingActualState.Disabled,"期望停用；未发现该本地端点映射");
     if(exact)return SetStatus(rule,PortMappingActualState.Present,"期望停用；完全匹配的来源未知映射仍保留，WEA 不会删除或认领。仅确认 ADB 映射存在，业务端点未验证");
     return SetStatus(rule,PortMappingActualState.Conflict,"期望停用；本地端点存在不匹配或多条映射，未清理");
    }
    if(onLocal.Count==0){if(!PersistOwnershipLocked(rule,false))return SetStatus(rule,PortMappingActualState.Failed,"映射已不存在，但所有权记录未能更新");return SetStatus(rule,PortMappingActualState.Disabled,"WEA 自有映射已不存在");}
    if(!exact)return SetStatus(rule,PortMappingActualState.Conflict,"映射端点或目标已变化；未删除任何映射");
    try{
    backend.Remove(device.Transport,rule.Direction,rule.WindowsPort,rule.AndroidPort);var after=ReadCurrent();var remaining=after.Where(x=>x.LocalEndpoint==local).ToList();if(remaining.Count>0){if(IsUniqueExact(remaining,device.Transport,remote))return SetStatus(rule,PortMappingActualState.Present,"已请求停用，但 WEA 自有映射仍存在；撤销尚未确认。业务端点未验证");return SetStatus(rule,PortMappingActualState.Conflict,"撤销后本地端点仍被占用；未继续清理");}if(!PersistOwnershipLocked(rule,false))return SetStatus(rule,PortMappingActualState.Failed,"映射已撤销，但所有权记录更新失败");return SetStatus(rule,PortMappingActualState.Disabled,"已撤销 WEA 自有映射并回读确认");}
    catch(Exception){return SetStatus(rule,PortMappingActualState.Failed,"撤销 WEA 自有映射失败或无法回读；未执行全量清理或重启共享 ADB");}
   }
#if WEA_Z2R_TEST
   if(rule.IsMqttPreset&&exact&&(!testReverseOwners.TryGetValue(rule.Id,out var ownerId)||ownerId!=confirmedId))return SetStatus(rule,PortMappingActualState.Conflict,"测试端口已有来源未知的映射；未复用或覆盖");
#endif
   if(exact)return SetStatus(rule,PortMappingActualState.Present,rule.IsOwnedByWea?"ADB 映射存在且与目标一致；业务端点可达性未验证":"完全匹配的来源未知 ADB 映射已复用；未认领、不会由 WEA 删除。业务端点可达性未验证");
   if(onLocal.Count>0)return SetStatus(rule,PortMappingActualState.Conflict,"ADB 本地端点已被其他映射占用；未覆盖");
#if WEA_Z2R_TEST
   if(rule.IsMqttPreset&&!testReverseExplicitEnable)return SetStatus(rule,PortMappingActualState.WaitingForDevice,"测试映射不会自动恢复；请重新启用测试桥接。");
#endif
   try{
#if WEA_Z2R_TEST
    if(rule.IsMqttPreset)testBackend.CreateConfirmed(confirmedId,rule.WindowsPort,rule.AndroidPort);else
#endif
    backend.CreateNoRebind(device.Transport,rule.Direction,rule.WindowsPort,rule.AndroidPort);var after=ReadCurrent();var created=after.Where(x=>x.LocalEndpoint==local).ToList();
    if(!IsUniqueExact(created,device.Transport,remote))return created.Count>0?SetStatus(rule,PortMappingActualState.Conflict,"创建后端点存在不匹配或多条映射；未清理"):SetStatus(rule,PortMappingActualState.Failed,"ADB 未能回读确认目标映射；不会清理其他映射");
    if(!rule.IsOwnedByWea&&!PersistOwnershipLocked(rule,true))
#if WEA_Z2R_TEST
    return SetStatus(rule,PortMappingActualState.Failed,"测试映射已创建但归属记录写入失败；映射保留且不会自动删除。");
#else
    return SetStatus(rule,PortMappingActualState.Present,"映射已创建并回读存在，但 WEA 所有权记录写入失败；映射保留且不会自动删除。业务端点未验证");
#endif
#if WEA_Z2R_TEST
    if(rule.IsMqttPreset)testReverseOwners[rule.Id]=confirmedId;
#endif
    return SetStatus(rule,PortMappingActualState.Present,"ADB 映射已创建并回读存在；业务端点可达性未验证");
   }catch(Exception){
    try{var after=ReadCurrent();var remaining=after.Where(x=>x.LocalEndpoint==local).ToList();
#if WEA_Z2R_TEST
    if(rule.IsMqttPreset&&remaining.Count>0)return SetStatus(rule,PortMappingActualState.Conflict,"创建失败且测试端口已有映射；来源无法确认，未复用或清理");
#endif
    if(IsUniqueExact(remaining,device.Transport,remote))return SetStatus(rule,PortMappingActualState.Present,"创建请求返回异常，但现有映射与目标完全匹配；按来源未知映射复用，不认领或删除。业务端点未验证");if(remaining.Count>0)return SetStatus(rule,PortMappingActualState.Conflict,"创建后端点被不匹配映射占用；未覆盖或清理");}catch{}
    return SetStatus(rule,PortMappingActualState.Failed,"ADB 创建映射失败或无法回读确认；未启动或重启共享服务");
   }
  }
  IList<AdbPortMappingEntry> ReadMappings(string transport,PortMappingDirection direction){var value=backend.List(transport,direction);if(value==null||value.Any(x=>x==null))throw new InvalidDataException("ADB returned an invalid mapping list");return value;}
  static bool IsUniqueExact(IList<AdbPortMappingEntry> entries,string transport,string remote){return entries.Count==1&&entries[0].Transport==transport&&entries[0].RemoteEndpoint==remote;}
  bool PersistOwnershipLocked(PortMappingRule rule,bool owned){if(rule.IsOwnedByWea==owned)return true;int index=rules.FindIndex(x=>x.Id==rule.Id);if(index<0)return false;var candidate=new List<PortMappingRule>(rules);candidate[index]=candidate[index].WithOwnership(owned);try{store.Save(Snapshot(devices,candidate));rules=candidate;return true;}catch(Exception){return false;}}
  PortMappingStatus SetStatus(PortMappingRule rule,PortMappingActualState state,string message){var value=new PortMappingStatus(rule.Id,state,message);statuses[rule.Id]=value;return value;}
  static string LocalEndpoint(PortMappingRule rule){return "tcp:"+(rule.Direction==PortMappingDirection.Forward?rule.WindowsPort:rule.AndroidPort);}
  static string RemoteEndpoint(PortMappingRule rule){return "tcp:"+(rule.Direction==PortMappingDirection.Forward?rule.AndroidPort:rule.WindowsPort);}
 }
}
