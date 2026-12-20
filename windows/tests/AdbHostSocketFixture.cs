using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Wea.Core;

internal static class AdbHostSocketFixture {
 static byte[] Read(Stream s,int n){var b=new byte[n];int k=0;while(k<n){int x=s.Read(b,k,n-k);if(x==0)throw new EndOfStreamException();k+=x;}return b;}
 static string Request(Stream s){int n=Convert.ToInt32(Encoding.ASCII.GetString(Read(s,4)),16);return Encoding.UTF8.GetString(Read(s,n));}
 internal static void RunProperty(){
  var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;Exception problem=null;
  var worker=new Thread(delegate(){try{using(var c=listener.AcceptTcpClient())using(var s=c.GetStream()){s.ReadTimeout=3000;if(Request(s)!="host:transport:usb-fixture")throw new Exception("transport request");s.Write(Encoding.ASCII.GetBytes("OKAY"),0,4);if(Request(s)!="shell,v2,raw:getprop ro.build.version.release")throw new Exception("property command");s.Write(Encoding.ASCII.GetBytes("OKAY"),0,4);var w=new BinaryWriter(s);var data=Encoding.UTF8.GetBytes("15\n");w.Write((byte)1);w.Write(data.Length);w.Write(data);w.Write((byte)3);w.Write(1);w.Write((byte)0);w.Flush();}}catch(Exception ex){problem=ex;}});worker.IsBackground=true;worker.Start();
  try{using(var c=new TcpClient("127.0.0.1",port)){c.ReceiveTimeout=3000;if(AdbHostDiscovery.QueryPropertyShell(c.GetStream(),"usb-fixture",AdbHostDiscovery.DeviceProperty.AndroidRelease)!="15")throw new Exception("property result");}if(!worker.Join(5000))throw new Exception("fixture timeout");if(problem!=null)throw new Exception("fixture failed",problem);}finally{listener.Stop();}
 }
 internal static void RunNetwork(){ TestNetwork(false);TestNetwork(true); }
 static void TestNetwork(bool pair){
  var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;Exception problem=null;
  var worker=new Thread(delegate(){try{using(var c=listener.AcceptTcpClient())using(var s=c.GetStream()){s.ReadTimeout=3000;string request=Request(s);string expected=pair?"host:pair:123456:192.0.2.1:1234":"host:connect:192.0.2.1:5555";if(request!=expected)throw new Exception("network request mismatch");string response=pair?"Successfully paired":"connected to 192.0.2.1:5555";byte[] data=Encoding.UTF8.GetBytes(response);byte[] prefix=Encoding.ASCII.GetBytes("OKAY"+data.Length.ToString("x4"));s.Write(prefix,0,prefix.Length);s.Write(data,0,data.Length);s.Flush();}}catch(Exception ex){problem=ex;}});worker.IsBackground=true;worker.Start();
  try{using(var c=new TcpClient("127.0.0.1",port)){c.ReceiveTimeout=3000;string result=pair?AdbHostDiscovery.QueryPair(c.GetStream(),"192.0.2.1:1234","123456"):AdbHostDiscovery.QueryConnect(c.GetStream(),"192.0.2.1:5555");if(result.Length==0)throw new Exception("missing result");}if(!worker.Join(5000))throw new Exception("fixture timeout");if(problem!=null)throw new Exception("fixture failed",problem);}finally{listener.Stop();}
 }
 internal static void Run(){
  var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();int port=((IPEndPoint)listener.LocalEndpoint).Port;Exception problem=null;
  var worker=new Thread(delegate(){try{using(var c=listener.AcceptTcpClient())using(var s=c.GetStream()){s.ReadTimeout=3000;if(Request(s)!="host:transport:usb-fixture")throw new Exception("transport request");s.Write(Encoding.ASCII.GetBytes("OKAY"),0,4);if(Request(s)!="shell,v2,raw:pm list packages")throw new Exception("shell request");s.Write(Encoding.ASCII.GetBytes("OKAY"),0,4);var w=new BinaryWriter(s);var data=Encoding.UTF8.GetBytes("package:org.fixture.example\n");w.Write((byte)1);w.Write(data.Length);w.Write(data);w.Write((byte)3);w.Write(1);w.Write((byte)0);w.Flush();}}catch(Exception ex){problem=ex;}});worker.IsBackground=true;worker.Start();
  try{using(var c=new TcpClient("127.0.0.1",port)){c.ReceiveTimeout=3000;var output=AdbHostDiscovery.QueryPackageShell(c.GetStream(),"usb-fixture");if(DeviceManager.ParsePackages(output).Count!=1)throw new Exception("package parse failed");}if(!worker.Join(5000))throw new Exception("fixture timeout");if(problem!=null)throw new Exception("fixture failed",problem);}finally{listener.Stop();}
 }
}
