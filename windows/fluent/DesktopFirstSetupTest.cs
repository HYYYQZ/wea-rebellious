#if WEA_FIRST_SETUP_TEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

namespace Wea.App;

// Explicitly enabled only in a developer build. Real pairing/broker state is not touched.
internal static class DesktopFirstSetupTest {
 internal static bool Enabled=>Environment.GetEnvironmentVariable("WEA_FIRST_SETUP_TEST")=="1";
 static readonly SemaphoreSlim active=new(1,1);
 static CancellationTokenSource running;
 internal static bool RequestClose(){
  var run=Volatile.Read(ref running);
  if(run==null)return true;
  try{run.Cancel();}catch(ObjectDisposedException){}
  return false;
 }
 const string HostName="wea-fixture.invalid";
 internal static async Task<DevicePreparationOutcome> Run(DevicePreparationTarget target,Func<AdbDevice> selected){
  if(!Enabled||!await active.WaitAsync(0))return DevicePreparationOutcome.NotReady;
  var expected=Environment.GetEnvironmentVariable("WEA_PAIRING_TEST_APK_SHA256")??"";
  int devicePort=0,hostPort=0;
  bool reverseCreated=false;
  using var listener=new TcpListener(IPAddress.Loopback,0);
  using var time=new CancellationTokenSource(TimeSpan.FromSeconds(45));
  Volatile.Write(ref running,time);
  bool finished=false;
  try{
   if(!Regex.IsMatch(expected,@"\A[0-9a-fA-F]{64}\z"))return DevicePreparationOutcome.NotReady;
   RequireSelection(target,selected);
   if(!StringComparer.OrdinalIgnoreCase.Equals(expected,AdbHostDiscovery.PairingTestApkHash(target.TransportId)))
    return DevicePreparationOutcome.NotReady;
   using var phone=ReadPhoneKey(target.TransportId);
   byte[] expectedKey=phone.ExportSubjectPublicKeyInfo();
   using var host=CreateHost();
   listener.Start();hostPort=((IPEndPoint)listener.LocalEndpoint).Port;
   var mappings=List(target);
   for(int i=0;i<6&&devicePort==0;i++){
    int candidate=RandomNumberGenerator.GetInt32(49152,65536);
    if(!mappings.Any(m=>m.LocalEndpoint=="tcp:"+candidate))devicePort=candidate;
   }
   if(devicePort==0)return DevicePreparationOutcome.NotReady;
   RequireSelection(target,selected);
   AdbHostDiscovery.WithTestReverse(s=>{AdbHostDiscovery.CreateTestReverse(s,target.TransportId,hostPort,devicePort);return true;},3000);
   reverseCreated=true;
   Console.WriteLine($"WEA-FIRST-SETUP TEST-REVERSE {target.TransportId} {devicePort} {hostPort}");
   if(!Owns(List(target),devicePort,hostPort))return DevicePreparationOutcome.NotReady;
   RequireSelection(target,selected);
   var offer=AdbHostDiscovery.StageTestPairing(target.TransportId,devicePort,Convert.ToBase64String(host.RawData));
   var stage=PairingConfigProbe.ParseStageReply(offer);
   RequireSelection(target,selected);
   if(stage==PairingConfigProbe.StageDecision.AlreadyConfigured)return DevicePreparationOutcome.TestAlreadyConfigured;
   if(stage==PairingConfigProbe.StageDecision.NotStaged)return DevicePreparationOutcome.NotReady;
   if(stage==PairingConfigProbe.StageDecision.Staged){
    RequireSelection(target,selected);
    var launch=AdbHostDiscovery.StartStagedTestPairing(target.TransportId);
    if(!Regex.IsMatch(launch,@"(?m)^Status: ok\s*$"))return DevicePreparationOutcome.NotReady;
   }
   using var socket=await listener.AcceptTcpClientAsync(time.Token);
   using var tls=new SslStream(socket.GetStream(),false,(_,remote,_,errors)=>Matches(remote,errors,expectedKey));
   await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{
    ServerCertificate=host,ClientCertificateRequired=true,EnabledSslProtocols=SslProtocols.Tls12
   },time.Token);
   var exchange=await PairingConfigProbe.ExchangeAsync(tls,target.TransportId,()=>{
    RequireSelection(target,selected);
    return true;
   },time.Token);
   finished=exchange==PairingConfigProbe.Result.TestSaved;
  }finally{
   try{
    if(reverseCreated){
     DeviceInitializationGuard.RequireCurrentConnection(AdbHostDiscovery.DiscoverRunningServer(3000),target.Transport,target.TransportId);
     if(Owns(List(target),devicePort,hostPort)){
      AdbHostDiscovery.WithTestReverse(s=>{AdbHostDiscovery.RemoveTestReverse(s,target.TransportId,devicePort);return true;},3000);
      if(Owns(List(target),devicePort,hostPort))throw new IOException("Test reverse still present after cleanup");
      Console.WriteLine($"WEA-FIRST-SETUP TEST-REVERSE-REMOVED {target.TransportId} {devicePort} {hostPort}");
     }
    }
   }finally{Volatile.Write(ref running,null);active.Release();}
  }
  return finished?DevicePreparationOutcome.TestConfigSaved:DevicePreparationOutcome.NotReady;
 }
 static void RequireSelection(DevicePreparationTarget target,Func<AdbDevice> selection){
  DeviceInitializationGuard.RequireCurrentConnection(AdbHostDiscovery.DiscoverRunningServer(3000),target.Transport,target.TransportId);
  var current=selection();
  if(current==null||current.Transport!=target.Transport||current.TransportId!=target.TransportId)
   throw new InvalidOperationException("Selected device changed during first setup");
 }
 static IList<AdbPortMappingEntry> List(DevicePreparationTarget target)=>AdbHostDiscovery.WithTestReverse(
  s=>AdbHostDiscovery.QueryTestReverse(s,target.Transport,target.TransportId),3000);
 static bool Owns(IList<AdbPortMappingEntry> maps,int devicePort,int hostPort)=>
  maps.Count(m=>m.LocalEndpoint=="tcp:"+devicePort)==1&&
  maps.Any(m=>m.LocalEndpoint=="tcp:"+devicePort&&m.RemoteEndpoint=="tcp:"+hostPort);
 static bool Matches(X509Certificate remote,SslPolicyErrors errors,byte[] expected){
  if(remote==null||(errors&~SslPolicyErrors.RemoteCertificateChainErrors)!=SslPolicyErrors.None)return false;
  using var cert=new X509Certificate2(remote);
  using var key=cert.GetECDsaPublicKey();
  return key!=null&&CryptographicOperations.FixedTimeEquals(key.ExportSubjectPublicKeyInfo(),expected);
 }
 static ECDsa ReadPhoneKey(string transportId){
  byte[] nonce=RandomNumberGenerator.GetBytes(32);
  var proof=AdbHostDiscovery.PairingTestProof(transportId,Convert.ToHexString(nonce).ToLowerInvariant());
  var pub=Regex.Match(proof,@"\bpub=([a-zA-Z0-9+/=]{10,512})(?=[,}\s])");
  var signature=Regex.Match(proof,@"\bproof=([a-zA-Z0-9+/=]{10,512})(?=[,}\s])");
  if(!pub.Success||!signature.Success)throw new InvalidDataException("Missing isolated companion proof");
  byte[] spki=Convert.FromBase64String(pub.Groups[1].Value);
  var key=ECDsa.Create();
  try{
   key.ImportSubjectPublicKeyInfo(spki,out int used);
   var challenge=Encoding.ASCII.GetBytes("WEA-TEST-ADB-IDENTITY-v1\0").Concat(nonce).ToArray();
   if(used!=spki.Length||key.KeySize!=256||!key.VerifyData(challenge,Convert.FromBase64String(signature.Groups[1].Value),
    HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))throw new InvalidDataException("Invalid isolated companion proof");
   return key;
  }catch{key.Dispose();throw;}
 }
 static X509Certificate2 CreateHost(){
  using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
  var req=new CertificateRequest("CN="+HostName,key,HashAlgorithmName.SHA256);
  var san=new SubjectAlternativeNameBuilder();san.AddDnsName(HostName);req.CertificateExtensions.Add(san.Build());
  req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
  req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new Oid("1.3.6.1.5.5.7.3.1")},true));
  using var created=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(5));
  byte[] pfx=created.Export(X509ContentType.Pfx);
  try{return new X509Certificate2(pfx,(string)null,X509KeyStorageFlags.UserKeySet);}
  finally{CryptographicOperations.ZeroMemory(pfx);}
 }
}
#endif
