using System;
using System.IO;
using System.Collections.Generic;
using Wea.Core;
namespace Wea.App {
 // UI depends on device operations, not on connection type or transport implementation.
 public interface IAppInventorySource { List<AdbDevice> Discover(); List<string> Packages(string transport); string Property(string transport,AdbHostDiscovery.DeviceProperty property); }
 public sealed record AppCatalog(IReadOnlyList<string> Packages,IDictionary<string,AppMetadata> Metadata);
 public sealed class AppMetadata { public string Label; public byte[] IconPng; public bool? IsSystem; public bool? HasLauncher; }
 public sealed class AppEntry {
  public string Package; public string Label; public byte[] IconPng; public bool? IsSystem; public bool? HasLauncher;
  public static List<AppEntry> Map(IList<string> packages,IDictionary<string,AppMetadata> metadata){
   var result=new List<AppEntry>();foreach(var package in packages){AppMetadata value=null;if(metadata!=null)metadata.TryGetValue(package,out value);
    string label=value==null?null:value.Label;if(String.IsNullOrWhiteSpace(label)||label.Length>255)label=package;else foreach(char c in label)if(Char.IsControl(c)){label=package;break;}
    byte[] icon=value==null?null:value.IconPng;if(icon!=null && (icon.Length<24 || icon.Length>262144 || icon[0]!=137 || icon[1]!=80 || icon[2]!=78 || icon[3]!=71 || icon[4]!=13 || icon[5]!=10 || icon[6]!=26 || icon[7]!=10 || icon[12]!=73 || icon[13]!=72 || icon[14]!=68 || icon[15]!=82 || ReadPngDimension(icon,16)<1 || ReadPngDimension(icon,16)>2048 || ReadPngDimension(icon,20)<1 || ReadPngDimension(icon,20)>2048))icon=null;
    result.Add(new AppEntry{Package=package,Label=label,IconPng=icon,IsSystem=value==null?null:value.IsSystem,HasLauncher=value==null?null:value.HasLauncher});}return result;
  }
  static long ReadPngDimension(byte[] b,int offset){return ((long)b[offset]<<24)|((long)b[offset+1]<<16)|((long)b[offset+2]<<8)|b[offset+3];}
  public bool Matches(string query){return Package.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0 || Label.IndexOf(query,StringComparison.OrdinalIgnoreCase)>=0;}
 }
 public sealed class SharedAdbInventorySource : IAppInventorySource {
  static void EnsureReady(){AdbServerAvailability.EnsureReady(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"platform-tools","adb.exe"));}
  public List<AdbDevice> Discover(){EnsureReady();return AdbHostDiscovery.DiscoverRunningServer(3000);}
  public List<string> Packages(string transport){EnsureReady();return AdbHostDiscovery.ListPackages(transport,5000);}
  public string Property(string transport,AdbHostDiscovery.DeviceProperty property){EnsureReady();return AdbHostDiscovery.GetProperty(transport,property,2000);}
 }
}
