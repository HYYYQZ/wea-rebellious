using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Wea.Core {
 // ADB host protocol. Never starts, stops, upgrades, or restarts a server.
 public static class AdbHostDiscovery {
  const int MaximumReply=65535;
  // Let the task/socket own their synchronization handles. In particular, do
  // not access or close IAsyncResult.AsyncWaitHandle after EndConnect.
  static void ConnectLoopback(TcpClient client,int port,int timeoutMs){
   try{if(!client.ConnectAsync(IPAddress.Loopback,port).Wait(timeoutMs))throw new TimeoutException("ADB server connection timed out");}
   catch(AggregateException ex){throw ex.GetBaseException();}
  }
  public static List<AdbDevice> DiscoverRunningServer(int timeoutMs) {return DiscoverRunningServer(timeoutMs,5037);}
  internal static List<AdbDevice> DiscoverRunningServer(int timeoutMs,int port) {
   if(timeoutMs<100 || timeoutMs>30000)throw new ArgumentOutOfRangeException("timeoutMs");
   using(var client=new TcpClient(AddressFamily.InterNetwork)) {
    ConnectLoopback(client,port,timeoutMs);
    client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;
    using(var stream=client.GetStream())return DeviceList.Parse(QueryDevices(stream));
   }
  }

  // Only asks the running host to identify its unique USB transport.
  // This does not approve a device or send a command to the phone.
  internal static string ReadUniqueUsbTransportId(int timeoutMs) {
   if(timeoutMs<100||timeoutMs>30000)throw new ArgumentOutOfRangeException(nameof(timeoutMs));
   using(var client=new TcpClient(AddressFamily.InterNetwork)){
    ConnectLoopback(client,5037,timeoutMs);
    client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;
    using(var stream=client.GetStream())return QueryUniqueUsbTransportId(stream);
   }
  }
  internal static string QueryUniqueUsbTransportId(Stream stream){
   SendRequest(stream,"host:tport:usb");
   CheckOkay(stream);
   var bytes=ReadExact(stream,8);
   ulong id=0;
   for(int i=7;i>=0;i--)id=(id<<8)|bytes[i];
   if(id==0)throw new InvalidDataException("ADB returned an invalid USB transport ID");
   return id.ToString(CultureInfo.InvariantCulture);
  }
  // The server implements the upstream host:connect and host:pair services.
  // No adb client process is launched, so it cannot replace a running server.
  public static string ConnectNetwork(string endpoint,int timeoutMs){ValidateEndpoint(endpoint);return QueryRunningHost("host:connect:"+endpoint,timeoutMs,null);}
  public static string DisconnectNetwork(string endpoint,int timeoutMs){
   ValidateEndpoint(endpoint);
   if(!endpoint.Contains(':') || !System.Net.IPEndPoint.TryParse(endpoint,out var address) || address.Port==0)
    throw new ArgumentException("An exact endpoint is required.");
   return QueryRunningHost("host:disconnect:"+endpoint,timeoutMs,null);
  }
  public static string PairWireless(string endpoint,string code,int timeoutMs){ValidateEndpoint(endpoint);ValidateCode(code);return QueryRunningHost("host:pair:"+code+":"+endpoint,timeoutMs,code);}
  static string QueryRunningHost(string request,int timeoutMs,string secret){
   if(timeoutMs<100 || timeoutMs>30000)throw new ArgumentOutOfRangeException("timeoutMs");
   using(var client=new TcpClient(AddressFamily.InterNetwork)){
    ConnectLoopback(client,5037,timeoutMs);
    client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;
    using(var stream=client.GetStream())return QueryHostService(stream,request,secret);
   }
  }
  public static string QueryConnect(Stream stream,string endpoint){ValidateEndpoint(endpoint);return QueryHostService(stream,"host:connect:"+endpoint,null);}
  public static string QueryPair(Stream stream,string endpoint,string code){ValidateEndpoint(endpoint);ValidateCode(code);return QueryHostService(stream,"host:pair:"+code+":"+endpoint,code);}
  static string QueryHostService(Stream stream,string request,string secret){
   if(stream==null || !stream.CanRead || !stream.CanWrite)throw new ArgumentException("Duplex stream required");
   try{SendRequest(stream,request);CheckOkay(stream);int length=ParseLength(ReadExact(stream,4));string result=Encoding.UTF8.GetString(ReadExact(stream,length));return secret==null?result:result.Replace(secret,"[redacted]");}
   catch(InvalidOperationException ex){if(secret==null)throw;throw new InvalidOperationException(ex.Message.Replace(secret,"[redacted]"));}
  }
  // ADB forward/reverse mutations return two status words: service acceptance
  // followed by operation result. Fixed nonzero TCP ports have no length-framed
  // result payload; that framing belongs to list/query services.
  static void ExecuteHostMutation(Stream stream,string request){
   if(stream==null || !stream.CanRead || !stream.CanWrite)throw new ArgumentException("Duplex stream required");
   SendRequest(stream,request);CheckOkay(stream);CheckOkay(stream);
  }
  static void ValidateEndpoint(string value){if(String.IsNullOrWhiteSpace(value)||value.Length>255||value.StartsWith("-"))throw new ArgumentException("Invalid endpoint");foreach(char c in value)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new ArgumentException("Invalid endpoint");}
  static void ValidateCode(string code){if(code==null || code.Length!=6)throw new ArgumentException("Pairing code must be six digits");foreach(char c in code)if(c<'0'||c>'9')throw new ArgumentException("Pairing code must be six digits");}
  public static List<string> ListPackages(string transport, int timeoutMs) {
   ValidateTransport(transport);if(timeoutMs<100 || timeoutMs>30000)throw new ArgumentOutOfRangeException("timeoutMs");
   using(var client=new TcpClient(AddressFamily.InterNetwork)) {
    ConnectLoopback(client,5037,timeoutMs);
    client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;
    using(var stream=client.GetStream())return DeviceManager.ParsePackages(QueryPackageShell(stream,transport));
   }
  }
  // Reuse the existing local ADB Host server. Mapping requests are always scoped
  // to one explicitly confirmed transport and never start/restart the server.
  public static List<AdbPortMappingEntry> ListPortMappings(string transport,PortMappingDirection direction,int timeoutMs) {
   ValidateTransport(transport);ValidateMappingDirection(direction);ValidateTimeout(timeoutMs);
   using(var client=new TcpClient(AddressFamily.InterNetwork)){ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;using(var stream=client.GetStream())return QueryPortMappings(stream,transport,direction);}
  }
  internal static List<AdbPortMappingEntry> QueryPortMappings(Stream stream,string transport,PortMappingDirection direction) {
   ValidateTransport(transport);ValidateMappingDirection(direction);if(stream==null||!stream.CanRead||!stream.CanWrite)throw new ArgumentException("Duplex stream required",nameof(stream));
   string payload;
   if(direction==PortMappingDirection.Forward)payload=QueryHostService(stream,"host:list-forward",null);
   else{SelectTransportForReverse(stream,transport);payload=QueryHostService(stream,"reverse:list-forward",null);}
   return ParsePortMappings(payload,transport,direction);
  }
  public static void CreatePortMapping(string transport,PortMappingDirection direction,int windowsPort,int androidPort,int timeoutMs) {
   ValidateTransport(transport);ValidateMappingDirection(direction);ValidateMappingPorts(windowsPort,androidPort);ValidateTimeout(timeoutMs);
   using(var client=new TcpClient(AddressFamily.InterNetwork)){ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;using(var stream=client.GetStream())CreatePortMapping(stream,transport,direction,windowsPort,androidPort);}
  }
  internal static void CreatePortMapping(Stream stream,string transport,PortMappingDirection direction,int windowsPort,int androidPort) {
   ValidateTransport(transport);ValidateMappingDirection(direction);ValidateMappingPorts(windowsPort,androidPort);if(stream==null||!stream.CanRead||!stream.CanWrite)throw new ArgumentException("Duplex stream required",nameof(stream));
   string request=direction==PortMappingDirection.Forward?"host-serial:"+transport+":forward:norebind:tcp:"+windowsPort+";tcp:"+androidPort:"reverse:forward:norebind:tcp:"+androidPort+";tcp:"+windowsPort;
   if(direction==PortMappingDirection.Forward)ExecuteHostMutation(stream,request);else{SelectTransportForReverse(stream,transport);ExecuteHostMutation(stream,request);}
  }
  public static void RemovePortMapping(string transport,PortMappingDirection direction,int windowsPort,int androidPort,int timeoutMs) {
   ValidateTransport(transport);ValidateMappingDirection(direction);ValidateMappingPorts(windowsPort,androidPort);ValidateTimeout(timeoutMs);
   using(var client=new TcpClient(AddressFamily.InterNetwork)){ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;using(var stream=client.GetStream())RemovePortMapping(stream,transport,direction,windowsPort,androidPort);}
  }
  internal static void RemovePortMapping(Stream stream,string transport,PortMappingDirection direction,int windowsPort,int androidPort) {
   ValidateTransport(transport);ValidateMappingDirection(direction);ValidateMappingPorts(windowsPort,androidPort);if(stream==null||!stream.CanRead||!stream.CanWrite)throw new ArgumentException("Duplex stream required",nameof(stream));
   string request=direction==PortMappingDirection.Forward?"host-serial:"+transport+":killforward:tcp:"+windowsPort:"reverse:killforward:tcp:"+androidPort;
   if(direction==PortMappingDirection.Forward)ExecuteHostMutation(stream,request);else{SelectTransportForReverse(stream,transport);ExecuteHostMutation(stream,request);}
  }
  static void SelectTransportForReverse(Stream stream,string transport){SendRequest(stream,"host:transport:"+transport);CheckOkay(stream);}
  internal static void SelectTransportIdForReverse(Stream stream,string transportId){ulong id;if(!UInt64.TryParse(transportId,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out id)||id==0)throw new ArgumentException("Invalid confirmed transport ID");SendRequest(stream,"host:transport-id:"+id.ToString(System.Globalization.CultureInfo.InvariantCulture));CheckOkay(stream);}
  internal static List<AdbPortMappingEntry> QueryTestReverse(Stream stream,string transport,string transportId){SelectTransportIdForReverse(stream,transportId);return ParsePortMappings(QueryHostService(stream,"reverse:list-forward",null),transport,PortMappingDirection.Reverse);}
  internal static void CreateTestReverse(Stream stream,string transportId,int windowsPort,int androidPort){ValidateMappingPorts(windowsPort,androidPort);SelectTransportIdForReverse(stream,transportId);ExecuteHostMutation(stream,"reverse:forward:norebind:tcp:"+androidPort+";tcp:"+windowsPort);}
  internal static void RemovePinnedReverse(Stream stream,string transportId,int androidPort){if(androidPort<1||androidPort>65535)throw new ArgumentOutOfRangeException(nameof(androidPort));SelectTransportIdForReverse(stream,transportId);ExecuteHostMutation(stream,"reverse:killforward:tcp:"+androidPort.ToString(CultureInfo.InvariantCulture));}
  internal static T WithTestReverse<T>(Func<Stream,T> action,int timeoutMs){ValidateTimeout(timeoutMs);using(var client=new TcpClient(AddressFamily.InterNetwork)){ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;using(var stream=client.GetStream())return action(stream);}}
#if WEA_FIRST_SETUP_TEST
  internal const string FirstSetupTestPackage = "org.wea.companion.pairingprobe";
  const string FirstSetupTestProvider = "content://"+FirstSetupTestPackage+".pairingidentity";
  internal static string PairingTestApkHash(string id,bool validation=false){
   var path=WithTestReverse(s=>QueryExactTestShell(s,id,"pm path "+(validation?"org.wea.companion.ordinarypairing":FirstSetupTestPackage)),3000).Trim();
   if(!System.Text.RegularExpressions.Regex.IsMatch(path,@"\Apackage:/data/app/[A-Za-z0-9./_=+~\-]+/base\.apk\z")||path.Contains("..",StringComparison.Ordinal))
    throw new InvalidDataException("Isolated companion APK not found");
   string reply=WithTestReverse(s=>QueryExactTestShell(s,id,"toybox sha256sum "+path.Substring(8)),3000);
   var hash=System.Text.RegularExpressions.Regex.Match(reply,@"\A([a-fA-F0-9]{64})\s");
   if(!hash.Success)throw new InvalidDataException("Isolated APK hash not available");
   return hash.Groups[1].Value;
  }
  internal static string PairingTestProof(string id,string nonce){
   if(!System.Text.RegularExpressions.Regex.IsMatch(nonce,@"\A[0-9a-f]{64}\z"))throw new ArgumentException("Invalid challenge");
   return WithTestReverse(s=>QueryExactTestShell(s,id,"content call --uri "+FirstSetupTestProvider+" --method prove --arg "+nonce),3000);
  }
  internal static string StageTestPairing(string id,int port,string certificate){
   if(port<49152||port>65535||!System.Text.RegularExpressions.Regex.IsMatch(certificate,@"\A[A-Za-z0-9+/=]{10,3072}\z"))throw new ArgumentException("Invalid public pairing offer");
   return WithTestReverse(s=>QueryExactTestShell(s,id,"content call --uri "+FirstSetupTestProvider+" --method prepare --arg "+port+":"+certificate),3000);
  }
  internal static string StartOrdinaryPairingValidation(string id){
   return WithTestReverse(s=>QueryExactTestShell(s,id,"am start -W -a org.wea.companion.action.FIRST_PAIRING -n org.wea.companion.ordinarypairing/org.wea.companion.MainActivity --activity-single-top"),4500);
  }
  internal static string StartStagedTestPairing(string id){
   return WithTestReverse(s=>QueryExactTestShell(s,id,"am start -W -n "+FirstSetupTestPackage+"/org.wea.companion.MainActivity --activity-single-top"),4500);
  }
#endif
#if WEA_MULTI_DESKTOP_PREVIEW
  internal static string StartAddDesktop(string id){
   return WithTestReverse(s=>QueryExactTestShell(s,id,"am start -W -a org.wea.companion.action.ADD_DESKTOP -n org.wea.companion/org.wea.companion.MainActivity --activity-single-top"),4500);
  }
#endif
  internal static string StartOrdinaryPairing(string id){
   return WithTestReverse(s=>QueryExactTestShell(s,id,"am start -W -a org.wea.companion.action.FIRST_PAIRING -n org.wea.companion/org.wea.companion.MainActivity --activity-single-top"),4500);
  }
  internal static void RemoveTestReverse(Stream stream,string id,int androidPort){
   PortMappingRule.ValidatePort(androidPort,nameof(androidPort));SelectTransportIdForReverse(stream,id);
   ExecuteHostMutation(stream,"reverse:killforward:tcp:"+androidPort);
  }
  internal static void RestoreMainDisplayPower(string epoch) =>
   WithTestReverse(s=>QueryExactTestShell(s,epoch,"cmd display power-on 0"),1200);
  static string QueryExactTestShell(Stream stream,string id,string verifiedCommand){
   SelectTransportIdForReverse(stream,id);
   return ReadFixedShell(stream,verifiedCommand);
  }
  // A user-requested exception for the standard companion, never global device power policy.
  internal static bool CompanionBatteryExemption(string epoch, bool? requested, Func<bool> authorized) =>
   ApplyCompanionBatteryExemption(requested, authorized, command =>
    WithTestReverse(s=>QueryExactTestShell(s,epoch,command),2500));
  internal static bool ApplyCompanionBatteryExemption(bool? requested, Func<bool> authorized, Func<string,string> Run) {
   const string query = "cmd deviceidle whitelist =org.wea.companion";
   if(!authorized()) throw new InvalidOperationException("Selected device changed.");
   if(!Run("pm path org.wea.companion").TrimStart().StartsWith("package:/",StringComparison.Ordinal))
    throw new InvalidOperationException("Standard WEA companion not installed.");
   bool Read() => Run(query).Trim() switch {
    "true" => true,
    "false" => false,
    _ => throw new InvalidOperationException("Unsupported battery exemption status.")
   };
   bool current=Read();
   if(requested is not bool desired || current==desired) return current;
   if(!authorized()) throw new InvalidOperationException("Selected device changed.");
   Run(desired ? "cmd deviceidle whitelist +org.wea.companion" : "cmd deviceidle whitelist -org.wea.companion");
   if(Read()!=desired) throw new InvalidOperationException("Battery exemption could not be verified.");
   return desired;
  }
  // Read only, on the exact already authenticated ADB transport. No wm override is issued.
  // Values are filtered on the phone: no network identifiers or raw dumps cross ADB.
  internal static string ReadDeviceTelemetryFields(string epoch) =>
   WithTestReverse(stream=>QueryExactTestShell(stream,epoch,DeviceTelemetryCommand),3500);
  // Match the primary RAT explicitly, not any inactive cell in the dump.
  // Separate fixed expressions avoid non-portable backreferences in ERE patterns.
  internal static string DeviceTelemetryCommand =>
   (@"dumpsys -t 1 battery 2>/dev/null | sed -nE 's/^[[:space:]]*(level|scale|status):[[:space:]]*([0-9]+)[[:space:]]*$/\1=\2/p'; " +
   """
   w="$(cmd wifi status 2>&1)"; wr=$?;
   if printf '%s\n' "$w" | grep -Eq '^(Permission [Dd]enial|SecurityException|java.lang.SecurityException)'; then echo wifiProbe=3;
   elif [ "$wr" -ne 0 ]; then echo wifiProbe=0;
   elif printf '%s\n' "$w" | grep -Eiq '^[[:space:]]*Wi-?fi is (not connected|disabled)'; then echo wifiProbe=2;
   else echo wifiProbe=1;
   printf '%s\n' "$w" | sed -nE '/^[[:space:]]*WifiInfo:.*Supplicant state: COMPLETED[,[:space:]]/s/.*,[[:space:]]*RSSI:[[:space:]]*(-[0-9]{1,3})([,[:space:]]|$).*/wifi=\1/p'; fi;
   """ + " " + CellularTelemetryCommand).Replace("\r\n","\n",StringComparison.Ordinal);
  // Stream the dump directly into a numeric-only filter. Android's external
  // printf cannot accept the full registry dump as one argument on busy phones.
  // Handle braced vendor NR records separately from comma-delimited AOSP rows.
  internal static string CellularTelemetryCommand { get; } =
   """
   c="$({ dumpsys -t 1 telephony.registry 2>&1; echo "weaCellExit=$?"; } | sed -nE '
   /^(Permission [Dd]enial|SecurityException|java.lang.SecurityException)/ { s/.*/denied/; p; d; }
   /^weaCellExit=[0-9]+$/ { p; d; }
   /^[[:space:]]*Phone Id[[:space:]]*=[[:space:]]*[0-9]+[[:space:]]*$/ { s/.*=[[:space:]]*([0-9]+)[[:space:]]*$/cellPhone=\1/; p; d; }
   s/^[[:space:]]*mActiveDataSubId[[:space:]]*=[[:space:]]*([0-9]+)[[:space:]]*$/cellActiveSub=\1/p;
   s/^[[:space:]]*mDefaultSubId[[:space:]]*=[[:space:]]*([0-9]+)[[:space:]]*$/cellDefaultSub=\1/p;
   s/^[[:space:]]*mDefaultPhoneId[[:space:]]*=[[:space:]]*([0-9]+)[[:space:]]*$/cellDefaultPhone=\1/p;
   """ + "\n" +
   String.Join(";", new[] {"Cdma","Gsm","Wcdma","Tdscdma","Lte","Nr"}.SelectMany(kind =>
   {
       string prefix = @"s/^[[:space:]]*mSignalStrength[[:space:]]*=[[:space:]]*SignalStrength:.*CellSignalStrength"+kind+
           @":[[:space:]]*(\{[^}]*|[^{},]*)[[:space:]]";
       string suffix = @"[[:space:]]*=[[:space:]]*([0-4])([[:space:]},]|$).*(primary|mPrimary)=CellSignalStrength"+
           kind+@"([[:space:]},]|$).*/cellRat="+(kind == "Nr" ? "5" : kind == "Lte" ? "4" : "0")+@"\3/";
       return new[] { prefix+"(miuiLevel)"+suffix, prefix+"(level|mLevel)"+suffix, @"/^cellRat=/ { p; d; }" };
   })) + """
   ' | head -n 64)";
   if printf '%s\n' "$c" | grep -qx denied; then echo cellProbe=3;
   elif printf '%s\n' "$c" | grep -qx 'weaCellExit=0'; then
     echo cellProbe=1; printf '%s\n' "$c" | sed -nE '/^cell(Phone|ActiveSub|DefaultSub|DefaultPhone)=[0-9]+$/p; /^cellRat=[045][0-4]$/ { p; s/^cellRat=[045]/cell=/; p; }';
   else echo cellProbe=0; fi
   """;
  internal static (int Width,int Height,int Dpi) ReadMainDisplayMetrics(string epoch) {
   var size=WithTestReverse(s=>QueryExactTestShell(s,epoch,"wm size"),1200);
   var density=WithTestReverse(s=>QueryExactTestShell(s,epoch,"wm density"),1200);
   return ParseMainDisplayMetrics(size,density);
  }
  internal static (int Width,int Height,int Dpi) ParseMainDisplayMetrics(string size,string density) {
   static System.Text.RegularExpressions.Match Read(string response,string key,string pattern) {
    var binding=System.Text.RegularExpressions.Regex.Match(response??"", "(?m)^Override "+key+@": "+pattern+@"\s*$");
    if(!binding.Success)binding=System.Text.RegularExpressions.Regex.Match(response??"", "(?m)^Physical "+key+@": "+pattern+@"\s*$");
    if(!binding.Success)throw new InvalidDataException("Main display metrics unavailable");
    return binding;
   }
   var d=Read(size,"size",@"(\d{2,4})x(\d{2,4})"); var p=Read(density,"density",@"(\d{2,4})");
   return (int.Parse(d.Groups[1].Value,CultureInfo.InvariantCulture),int.Parse(d.Groups[2].Value,CultureInfo.InvariantCulture),int.Parse(p.Groups[1].Value,CultureInfo.InvariantCulture));
  }
  static void ValidateTimeout(int timeoutMs){if(timeoutMs<100||timeoutMs>30000)throw new ArgumentOutOfRangeException(nameof(timeoutMs));}
  static void ValidateMappingDirection(PortMappingDirection direction){if(direction!=PortMappingDirection.Forward&&direction!=PortMappingDirection.Reverse)throw new ArgumentOutOfRangeException(nameof(direction));}
  static void ValidateMappingPorts(int windowsPort,int androidPort){PortMappingRule.ValidatePort(windowsPort,nameof(windowsPort));PortMappingRule.ValidatePort(androidPort,nameof(androidPort));}
  static List<AdbPortMappingEntry> ParsePortMappings(string payload,string transport,PortMappingDirection direction){
   if(payload==null)throw new InvalidDataException("Missing ADB mapping response");if(payload.IndexOf('\ufffd')>=0)throw new InvalidDataException("Invalid UTF-8 in ADB mapping response");
   var result=new List<AdbPortMappingEntry>();if(payload.Length==0)return result;string[] lines=payload.Split('\n');if(lines.Length>2048)throw new InvalidDataException("Too many ADB mappings");
   foreach(string raw in lines){string line=raw.Trim();if(line.Length==0)continue;string[] fields=line.Split(new[]{' ','\t'},StringSplitOptions.RemoveEmptyEntries);if(fields.Length!=3)throw new InvalidDataException("Invalid ADB mapping line");
    if(direction==PortMappingDirection.Forward){result.Add(new AdbPortMappingEntry(fields[0],ValidateMappingEndpoint(fields[1]),ValidateMappingEndpoint(fields[2])));}
    else{ValidateMappingCategory(fields[0]);result.Add(new AdbPortMappingEntry(transport,ValidateMappingEndpoint(fields[1]),ValidateMappingEndpoint(fields[2])));}
   }return result;
  }
  static void ValidateMappingCategory(string value){if(String.IsNullOrWhiteSpace(value)||value.Length>512)throw new InvalidDataException("Invalid ADB mapping category");foreach(char c in value)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new InvalidDataException("Invalid ADB mapping category");}
  static string ValidateMappingEndpoint(string value){
   if(String.IsNullOrWhiteSpace(value)||value.Length>255)throw new InvalidDataException("Invalid ADB mapping endpoint");
   foreach(char c in value)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new InvalidDataException("Invalid ADB mapping endpoint");
   int separator=value.IndexOf(':');if(separator<1||separator==value.Length-1)throw new InvalidDataException("Invalid ADB mapping endpoint");
   string kind=value.Substring(0,separator),argument=value.Substring(separator+1);foreach(char c in kind)if(!((c>='a'&&c<='z')||(c>='A'&&c<='Z')||(c>='0'&&c<='9')||c=='_'||c=='-'))throw new InvalidDataException("Invalid ADB mapping endpoint type");
   if(kind=="tcp"||kind=="vsock"){int port;if(argument.Any(c=>c<'0'||c>'9')||!Int32.TryParse(argument,NumberStyles.None,CultureInfo.InvariantCulture,out port)||port<1||port>65535)throw new InvalidDataException("Invalid TCP port in ADB mapping endpoint");}
   else if(kind=="jdwp"){int pid;if(argument.Any(c=>c<'0'||c>'9')||!Int32.TryParse(argument,NumberStyles.None,CultureInfo.InvariantCulture,out pid)||pid<1)throw new InvalidDataException("Invalid JDWP process id in ADB mapping endpoint");}
   return value;
  }
  // Connect only to loopback ADB, without launching an adb client or server.
  // The returned client owns its stream. A successful connection does not
  // authenticate either endpoint and must not carry private notifications yet.
  public static Task<TcpClient> ConnectCompanionAsync(string transport,int timeoutMs,CancellationToken cancellationToken){return ConnectCompanionAsync(transport,timeoutMs,cancellationToken,5037);}
  internal static Task<TcpClient> ConnectCompanionAsync(string transport,int timeoutMs,CancellationToken cancellationToken,int port){
   ValidateTransport(transport);
   return ConnectCompanionCoreAsync("host:transport:"+transport,timeoutMs,cancellationToken,port);
  }
  // This ID is scoped to a running ADB host; it is not authenticated app identity.
  internal static Task<TcpClient> ConnectCompanionByTransportIdAsync(string transportId,int timeoutMs,CancellationToken cancellationToken,int port){
   if(!UInt64.TryParse(transportId,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
    throw new ArgumentException("Invalid confirmed transport ID",nameof(transportId));
   return ConnectCompanionCoreAsync("host:transport-id:"+id.ToString(CultureInfo.InvariantCulture),timeoutMs,cancellationToken,port);
  }
  internal static Task<TcpClient> ConnectFirstPairingByTransportIdAsync(string transportId,int timeoutMs,CancellationToken cancellationToken,int port=5037,bool validation=false,bool addingDesktop=false){
   if(!UInt64.TryParse(transportId,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id==0)
    throw new ArgumentException("Invalid confirmed transport ID",nameof(transportId));
   return ConnectCompanionCoreAsync("host:transport-id:"+id.ToString(CultureInfo.InvariantCulture),timeoutMs,cancellationToken,port,addingDesktop && !validation ? "localabstract:wea-add-desktop-v2" : validation?"localabstract:wea-first-setup-fixture-v1":"localabstract:wea-first-setup-v1");
  }
  static async Task<TcpClient> ConnectCompanionCoreAsync(string selectionRequest,int timeoutMs,CancellationToken cancellationToken,int port,string destination="localabstract:wea-companion-v1"){
   if(timeoutMs<100||timeoutMs>30000)throw new ArgumentOutOfRangeException("timeoutMs");if(port<1||port>65535)throw new ArgumentOutOfRangeException("port");
   cancellationToken.ThrowIfCancellationRequested();var client=new TcpClient(AddressFamily.InterNetwork);
   var work=Task.Run(async delegate{await client.ConnectAsync(IPAddress.Loopback,port).ConfigureAwait(false);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;NegotiateCompanionChannelCore(client.GetStream(),selectionRequest,destination);});
   try{
    var deadline=Task.Delay(timeoutMs,cancellationToken);var completed=await Task.WhenAny(work,deadline).ConfigureAwait(false);
    if(completed!=work){client.Close();cancellationToken.ThrowIfCancellationRequested();throw new TimeoutException("ADB companion connection timed out");}
    await work.ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();return client;
   }catch{
    client.Close();
    // Closing the socket interrupts pending I/O; observe a late worker failure.
    ObserveFault(work);
    throw;
   }
  }
  static void ObserveFault(Task task){task.ContinueWith(t=>{var ignored=t.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);}
  // Negotiate the existing companion's fixed Android localabstract socket over
  // an already-connected ADB host stream. This creates no TCP forward and never
  // launches or replaces adb. Stream ownership remains with the caller.
  // A successful ADB transport negotiation is NOT peer authentication; do not
  // send notifications until the complete authenticated channel is available.
  public static void NegotiateCompanionChannel(Stream stream,string transport) {
   ValidateTransport(transport);
   NegotiateCompanionChannelCore(stream,"host:transport:"+transport);
  }
  static void NegotiateCompanionChannelCore(Stream stream,string selectionRequest,string destination="localabstract:wea-companion-v1"){
   if(stream==null || !stream.CanRead || !stream.CanWrite)throw new ArgumentException("Duplex stream required");
   SendRequest(stream,selectionRequest);CheckCompanionOkay(stream,"ADB transport selection rejected");
   SendRequest(stream,destination);CheckCompanionOkay(stream,"ADB companion channel rejected");
  }
  static void CheckCompanionOkay(Stream stream,string safeMessage){try{CheckOkay(stream);}catch(InvalidOperationException){throw new InvalidOperationException(safeMessage);}}
  public enum DeviceProperty { Model, Manufacturer, AndroidRelease, SdkVersion, Abi }
  static string PropertyName(DeviceProperty property){switch(property){case DeviceProperty.Model:return "ro.product.model";case DeviceProperty.Manufacturer:return "ro.product.manufacturer";case DeviceProperty.AndroidRelease:return "ro.build.version.release";case DeviceProperty.SdkVersion:return "ro.build.version.sdk";case DeviceProperty.Abi:return "ro.product.cpu.abi";default:throw new ArgumentOutOfRangeException("property");}}
  public static string GetProperty(string transport,DeviceProperty property,int timeoutMs){
   string name=PropertyName(property);ValidateTransport(transport);if(timeoutMs<100||timeoutMs>30000)throw new ArgumentOutOfRangeException("timeoutMs");
   using(var client=new TcpClient(AddressFamily.InterNetwork)){ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;using(var stream=client.GetStream())return QueryPropertyShell(stream,transport,property);}
  }
  public static string QueryPropertyShell(Stream stream,string transport,DeviceProperty property){string value=QueryFixedShell(stream,transport,"getprop "+PropertyName(property)).Trim();if(value.Length>1024)throw new InvalidDataException("Device property too long");return value;}
  // Fixed command only, with shell v2 exit status. Never execute caller-supplied shell text.
  public static string QueryPackageShell(Stream stream,string transport) {return QueryFixedShell(stream,transport,"pm list packages");}
#if WEA_Z2R_TEST
  // Read-only metadata extraction through the already-running ADB Host. The
  // caller must resolve the transport from a current confirmed WEA identity.
  public static string QueryTestCompanionMetadata(string transport,int timeoutMs) {
   ValidateTransport(transport);if(timeoutMs<100||timeoutMs>30000)throw new ArgumentOutOfRangeException(nameof(timeoutMs));
   using(var client=new TcpClient(AddressFamily.InterNetwork)){
    ConnectLoopback(client,5037,timeoutMs);client.ReceiveTimeout=timeoutMs;client.SendTimeout=timeoutMs;
    using(var stream=client.GetStream())return QueryFixedShell(stream,transport,"am instrument -w -r org.wea.companion/.MetadataInstrumentation");
   }
  }
#endif
  static string QueryFixedShell(Stream stream,string transport,string command) {
   ValidateTransport(transport);if(stream==null || !stream.CanRead || !stream.CanWrite)throw new ArgumentException("Duplex stream required");
   SendRequest(stream,"host:transport:"+transport);CheckOkay(stream);
   return ReadFixedShell(stream,command);
  }

  // Package operations use the already-running loopback host, never a client
  // process that could replace it. The caller supplies only validated commands.
  internal static (int Code,string Stdout,string Stderr) RunPackageShell(string epoch,string command,Func<bool> authorized,Stream input=null,int hostPort=5037){
   if(!authorized())throw new InvalidOperationException("Selected device changed.");
   using var client=new TcpClient(AddressFamily.InterNetwork);
   using var time=new CancellationTokenSource(input==null?TimeSpan.FromSeconds(18):TimeSpan.FromMinutes(4));
   using var cancel=time.Token.Register(client.Dispose);
   ConnectLoopback(client,hostPort,2500);
   client.ReceiveTimeout=input==null?12000:60000;
   client.SendTimeout=input==null?12000:30000;
   using var stream=client.GetStream();
   SelectTransportIdForReverse(stream,epoch);
   if(!authorized())throw new InvalidOperationException("Selected device changed.");
   SendRequest(stream,"shell,v2,raw:"+command);
   CheckOkay(stream);
   if(input==null)return ReadPackageShellResult(stream);
   // Read concurrently so a device rejecting the install cannot block the
   // writer behind full stdout/stderr buffers.
   var result=Task.Run(()=>ReadPackageShellResult(stream));
   try{
    byte[] bytes=new byte[8192],header=new byte[5];
    for(int n;(n=input.Read(bytes,0,bytes.Length))!=0;){
     time.Token.ThrowIfCancellationRequested();
     if(result.IsCompleted){
      var early=result.GetAwaiter().GetResult();
      if(early.Code==0)throw new InvalidDataException("Install reported success before receiving the APK.");
      return early;
     }
     System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1),n); // stdin id 0
     stream.Write(header);stream.Write(bytes,0,n);
    }
    stream.Write(new byte[]{4,0,0,0,0}); // close stdin, keep stdout/exit open
   }catch(IOException){
    if(result.IsCompletedSuccessfully && result.Result.Code!=0)return result.Result;
    client.Dispose();
    try{result.GetAwaiter().GetResult();}catch(Exception){}
    throw;
   }catch(Exception){
    client.Dispose();
    try{result.GetAwaiter().GetResult();}catch(Exception){}
    throw;
   }
   return result.GetAwaiter().GetResult();
  }
  static (int Code,string Stdout,string Stderr) ReadPackageShellResult(Stream stream){
   using var stdout=new MemoryStream();
   using var stderr=new MemoryStream();
   for(int i=0;i<4096;i++){
    int id=stream.ReadByte();
    if(id<0)throw new EndOfStreamException("Missing shell exit packet.");
    uint n=System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ReadExact(stream,4));
    if(n>1048576||stdout.Length+stderr.Length+n>2097152)throw new InvalidDataException("Shell output too large.");
    var data=ReadExact(stream,(int)n);
    if(id==1)stdout.Write(data);
    else if(id==2)stderr.Write(data);
    else if(id==3&&n==1)return(data[0],Encoding.UTF8.GetString(stdout.ToArray()),Encoding.UTF8.GetString(stderr.ToArray()));
    else throw new InvalidDataException("Unexpected shell packet.");
   }
   throw new InvalidDataException("Too many shell packets.");
  }
  static string ReadFixedShell(Stream stream,string command){
   SendRequest(stream,"shell,v2,raw:"+command);CheckOkay(stream);
   using(var stdout=new MemoryStream())using(var stderr=new MemoryStream()){
    for(int packets=0;packets<4096;packets++){
     int id=stream.ReadByte();if(id<0)throw new EndOfStreamException("Missing shell exit packet");byte[] length=ReadExact(stream,4);
     uint n=(uint)length[0]|((uint)length[1]<<8)|((uint)length[2]<<16)|((uint)length[3]<<24);
     if(n>1048576 || stdout.Length+stderr.Length+n>2097152)throw new InvalidDataException("Shell output too large");
     byte[] body=ReadExact(stream,(int)n);
     if(id==1)stdout.Write(body,0,body.Length);else if(id==2)stderr.Write(body,0,body.Length);else if(id==3){if(n!=1)throw new InvalidDataException("Invalid shell exit packet");if(body[0]!=0)throw new InvalidOperationException("Read-only device query failed: "+Encoding.UTF8.GetString(stderr.ToArray()).Trim());return Encoding.UTF8.GetString(stdout.ToArray());}else throw new InvalidDataException("Unexpected shell packet");
    }
    throw new InvalidDataException("Too many shell packets");
   }
  }
  static void ValidateTransport(string value){if(String.IsNullOrWhiteSpace(value)||value.Length>512||value.StartsWith("-"))throw new ArgumentException("Invalid transport");foreach(char c in value)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new ArgumentException("Invalid transport");}
  static void SendRequest(Stream stream,string command){byte[] body=Encoding.UTF8.GetBytes(command);if(body.Length>MaximumReply)throw new ArgumentException("Request too long");byte[] prefix=Encoding.ASCII.GetBytes(body.Length.ToString("x4"));stream.Write(prefix,0,prefix.Length);stream.Write(body,0,body.Length);stream.Flush();}
  static void CheckOkay(Stream stream){string status=Encoding.ASCII.GetString(ReadExact(stream,4));if(status=="FAIL"){int n=ParseLength(ReadExact(stream,4));throw new InvalidOperationException("ADB request failed: "+Encoding.UTF8.GetString(ReadExact(stream,n)));}if(status!="OKAY")throw new InvalidDataException("Invalid ADB status");}
  // Stream is an already-connected duplex channel; this function sends only host:devices-l.
  public static string QueryDevices(Stream stream) {
   if(stream==null || !stream.CanRead || !stream.CanWrite)throw new ArgumentException("Duplex stream required");
   const string command="host:devices-l";byte[] request=Encoding.ASCII.GetBytes(command.Length.ToString("x4")+command);stream.Write(request,0,request.Length);stream.Flush();
   string status=Encoding.ASCII.GetString(ReadExact(stream,4));
   if(status=="FAIL") {int n=ParseLength(ReadExact(stream,4));string error=Encoding.UTF8.GetString(ReadExact(stream,n));throw new InvalidOperationException("ADB server rejected device discovery: "+error);}
   if(status!="OKAY")throw new InvalidDataException("Invalid ADB server response");
   int length=ParseLength(ReadExact(stream,4));return Encoding.UTF8.GetString(ReadExact(stream,length));
  }
  static int ParseLength(byte[] bytes){int result=0;foreach(byte b in bytes){int v=b>=48&&b<=57?b-48:b>=65&&b<=70?b-55:b>=97&&b<=102?b-87:-1;if(v<0)throw new InvalidDataException("Invalid ADB response length");result=result*16+v;}if(result>MaximumReply)throw new InvalidDataException("ADB response too large");return result;}
  static byte[] ReadExact(Stream stream,int length){var bytes=new byte[length];int offset=0;while(offset<length){int n=stream.Read(bytes,offset,length-offset);if(n<=0)throw new EndOfStreamException("Truncated ADB server response");offset+=n;}return bytes;}
 }
}
