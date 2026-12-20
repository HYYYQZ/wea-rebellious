using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace Wea.Core {
 // Start the server entrypoint directly, not "adb start-server". The latter
 // may kill an existing server on version mismatch. No code here kills a server.
 public sealed class DefaultAdbServerRuntime : IAdbServerRuntime {
  readonly string adb; readonly int port;
  public DefaultAdbServerRuntime(string executable) : this(executable,5037) {}
  internal DefaultAdbServerRuntime(string executable,int testPort) {if(String.IsNullOrWhiteSpace(executable) || !Path.IsPathRooted(executable))throw new ArgumentException("An absolute bundled ADB path is required");if(testPort<1 || testPort>65535)throw new ArgumentOutOfRangeException("testPort");adb=Path.GetFullPath(executable);port=testPort;}
  public AdbServerState Probe() {
   try {AdbHostDiscovery.DiscoverRunningServer(4000,port);return AdbServerState.Ready;}
   catch(SocketException e){return e.SocketErrorCode==SocketError.ConnectionRefused?AdbServerState.Refused:AdbServerState.Unknown;}
   catch(Exception){return AdbServerState.Unknown;}
  }
  public ProcessStartInfo CreateStartInfo(){
   var info=new ProcessStartInfo(adb,"-L tcp:"+port.ToString(System.Globalization.CultureInfo.InvariantCulture)+" server nodaemon");info.UseShellExecute=false;info.CreateNoWindow=true;info.WorkingDirectory=Path.GetDirectoryName(adb);
   // Avoid inherited overrides routing the daemon to an unintended server/port.
   info.EnvironmentVariables.Remove("ADB_SERVER_SOCKET");info.EnvironmentVariables.Remove("ANDROID_ADB_SERVER_PORT");
   return info;
  }
  public void StartDirectServer(){if(!File.Exists(adb))throw new FileNotFoundException("Bundled ADB is missing",adb);using(var child=Process.Start(CreateStartInfo())){if(child==null)throw new InvalidOperationException("ADB server could not start");}}
  public void Delay(int milliseconds){Thread.Sleep(milliseconds);}
 }
 public static class AdbServerAvailability {
  static readonly object gate=new object();
  public static void EnsureReady(string bundledAdbPath){lock(gate){new AdbServerCoordinator(new DefaultAdbServerRuntime(bundledAdbPath)).EnsureReady();}}
 }
}
