using System;
using System.Collections.Generic;
using System.Globalization;

namespace Wea.Core {
 // Pure argument planning: no process start, network connection, or phone action.
 public sealed class ScrcpyLaunchPlan {
  public readonly IList<string> Arguments;
  private ScrcpyLaunchPlan(string[] arguments) { Arguments=Array.AsReadOnly(arguments); }
  public static ScrcpyLaunchPlan Create(string transport, string packageName, int width, int height, int dpi, bool dynamicResolution) {
   return Create(transport,packageName,width,height,dpi,dynamicResolution,false);
  }
  // The separate legacy IME client commits non-ASCII text through scrcpy's
  // clipboard-paste path. Disable continuous autosync, but the paste can still
  // temporarily overwrite the Android clipboard.
  public static ScrcpyLaunchPlan Create(string transport, string packageName, int width, int height, int dpi, bool dynamicResolution, bool imeAssist) {
   return CreateDisplay(transport,packageName,width,height,dpi,dynamicResolution,imeAssist);
  }
  public static ScrcpyLaunchPlan CreateWithMainDisplayGeometry(string transport,string packageName) {
   ValidateTransport(transport); ValidatePackage(packageName);
   return new ScrcpyLaunchPlan(new[] { "--serial="+transport, "--new-display", "--start-app="+packageName });
  }
  internal static ScrcpyLaunchPlan CreateAdaptive(string transport,string packageName,
      (int Width,int Height,int Dpi) main,int desktopWidth,int desktopHeight) {
   if(main.Width is < 100 or > 8192 || main.Height is < 100 or > 8192 || main.Dpi is < 72 or > 1000 ||
       desktopWidth < 200 || desktopHeight < 200) throw new ArgumentOutOfRangeException(nameof(main));
   double scale=Math.Min(1,Math.Min(desktopWidth/(double)main.Width,desktopHeight/(double)main.Height));
   int width=Math.Max(100,(int)Math.Round(main.Width*scale/2)*2),height=Math.Max(100,(int)Math.Round(main.Height*scale/2)*2);
   int dpi=(int)Math.Round(main.Dpi*scale);
   if(dpi<72)throw new ArgumentOutOfRangeException(nameof(main),"Window too small for adaptive display.");
   return CreateDisplay(transport,packageName,width,height,dpi,true,false);
  }
  static ScrcpyLaunchPlan CreateDisplay(string transport,string packageName,int width,int height,int? dpi,bool dynamicResolution,bool imeAssist) {
   ValidateTransport(transport); ValidatePackage(packageName);
   if(width<100 || width>8192 || height<100 || height>8192)throw new ArgumentOutOfRangeException("width", "Display dimensions must be 100..8192");
   if(dpi.HasValue && (dpi.Value<72 || dpi.Value>1000))throw new ArgumentOutOfRangeException("dpi", "Display DPI must be 72..1000");
   var arguments=new List<string>();
   arguments.Add("--serial="+transport);
   arguments.Add("--new-display="+width.ToString(CultureInfo.InvariantCulture)+"x"+height.ToString(CultureInfo.InvariantCulture)+(dpi.HasValue?"/"+dpi.Value.ToString(CultureInfo.InvariantCulture):String.Empty));
   if(dynamicResolution){arguments.Add("--flex-display");arguments.Add("--render-fit=letterbox");}
   arguments.Add("--start-app="+packageName);
   if(imeAssist){
    arguments.Add("--no-audio");
    arguments.Add("--keyboard=sdk");
    arguments.Add("--display-ime-policy=hide");
    arguments.Add("--no-clipboard-autosync");
   }
   return new ScrcpyLaunchPlan(arguments.ToArray());
  }
  static void ValidateTransport(string value) {
   if(String.IsNullOrWhiteSpace(value)||value.Length>512||value.StartsWith("-"))throw new ArgumentException("Invalid ADB transport");
   foreach(char c in value)if(Char.IsWhiteSpace(c)||Char.IsControl(c))throw new ArgumentException("Invalid ADB transport");
  }
  static void ValidatePackage(string value) {
   if(String.IsNullOrEmpty(value)||value.Length>255)throw new ArgumentException("Invalid application package");
   string[] segments=value.Split('.');if(segments.Length<2)throw new ArgumentException("Invalid application package");
   foreach(string part in segments){if(part.Length==0 || !IsLetter(part[0]))throw new ArgumentException("Invalid application package");foreach(char c in part)if(!IsLetter(c) && !(c>='0'&&c<='9') && c!='_')throw new ArgumentException("Invalid application package");}
  }
  static bool IsLetter(char c){return (c>='a'&&c<='z') || (c>='A'&&c<='Z');}
 }
}
