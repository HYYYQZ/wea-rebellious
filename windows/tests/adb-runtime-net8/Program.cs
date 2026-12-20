using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Wea.Core;
class RuntimeTests {
 static void Assert(bool ok,string message){if(!ok)throw new Exception(message);}
 static void ReadExact(Stream stream,byte[] data){int at=0;while(at<data.Length){int n=stream.Read(data,at,data.Length-at);if(n==0)throw new EndOfStreamException();at+=n;}}
 static int Main(string[] args){
  if(args.Length==1 && args[0]=="--print-cellular-fixture-command"){Console.Write(AdbHostDiscovery.CellularTelemetryCommand);return 0;}
  if(args.Length==1 && args[0]=="--print-telemetry-fixture-command"){
   string command=AdbHostDiscovery.DeviceTelemetryCommand;
   Assert(!command.Contains('\r'),"Android telemetry command must use LF even when its source file uses CRLF");
   Console.Write(command);return 0;
  }
  string fake=Path.GetFullPath(args[0]);int count=100;
  var reserve=new TcpListener(IPAddress.Loopback,0);reserve.Start();int port=((IPEndPoint)reserve.LocalEndpoint).Port;reserve.Stop();
  var runtime=new DefaultAdbServerRuntime(fake,port);
  for(int i=0;i<3;i++)Assert(runtime.Probe()==AdbServerState.Refused,"refusal classification at "+i);
  new AdbServerCoordinator(runtime).EnsureReady(); // fake server accepts one probe and exits
  var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int reusePort=((IPEndPoint)listener.LocalEndpoint).Port;Exception error=null;
  var thread=new Thread(()=>{try{for(int i=0;i<count;i++){using(var client=listener.AcceptTcpClient())using(var stream=client.GetStream()){stream.ReadTimeout=3000;var b=new byte[18];ReadExact(stream,b);Assert(Encoding.ASCII.GetString(b)=="000ehost:devices-l","unexpected request");var r=Encoding.ASCII.GetBytes("OKAY0000");stream.Write(r,0,r.Length);}}}catch(Exception e){error=e;}});thread.IsBackground=true;thread.Start();
  try{var reused=new DefaultAdbServerRuntime(Path.Combine(Path.GetDirectoryName(fake),"wea-no-such-adb.exe"),reusePort);for(int i=0;i<count;i++)new AdbServerCoordinator(reused).EnsureReady();Assert(thread.Join(10000),"reuse fixture timeout");Assert(error==null,"reuse fixture: "+error);}
  finally{listener.Stop();}
  var invalid=new TcpListener(IPAddress.Loopback,0);invalid.Start();int invalidPort=((IPEndPoint)invalid.LocalEndpoint).Port;
  var worker=new Thread(()=>{using(var c=invalid.AcceptTcpClient())using(var stream=c.GetStream()){var b=new byte[18];ReadExact(stream,b);var bytes=Encoding.ASCII.GetBytes("NOPE");stream.Write(bytes,0,bytes.Length);}});worker.IsBackground=true;worker.Start();bool rejected=false;
  try{try{new AdbServerCoordinator(new DefaultAdbServerRuntime(Path.Combine(Path.GetDirectoryName(fake),"wea-no-such-adb.exe"),invalidPort)).EnsureReady();}catch(InvalidOperationException){rejected=true;}Assert(rejected,"unknown listener should not start another server");Assert(worker.Join(5000),"invalid fixture timeout");}
  finally{invalid.Stop();}
  Console.WriteLine(".NET 8 isolated server tests passed: 3 refusals, fake start, 100 reuse probes, unknown listener refused");return 0;
 }
}
