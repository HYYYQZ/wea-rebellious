using System;
using Wea.Core;
class Program {
 static int Main(string[] args) { try {
  string path=Environment.GetEnvironmentVariable("WEA_ADB") ?? "adb.exe"; var manager=new DeviceManager(new AdbProcess(path));
  if(args.Length==1 && args[0]=="devices") {foreach(var d in manager.Discover()) Console.WriteLine("{0}\t{1}\t{2}\t{3}",d.Transport,d.State,d.Model,d.TransportId); return 0;}
  Console.Error.WriteLine("Usage: WEA devices (set WEA_ADB to override adb.exe)"); return 2;
 }catch(Exception e){Console.Error.WriteLine(e.Message);return 1;} }
}
