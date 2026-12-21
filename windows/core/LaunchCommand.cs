using System;
using System.Globalization;

namespace Wea.Core {
 // Parses an explicit launch request without starting processes or touching ADB.
 public sealed class LaunchCommand {
  public string Transport { get; private set; }
  public string Package { get; private set; }
  public bool ImeMode { get; private set; }
  public ScrcpyLaunchPlan Plan { get; private set; }
  public string WindowTitle { get; private set; }
  internal bool ForwardAudio { get; private set; } = false;
  internal LaunchCommand WithForwardAudio(bool enabled) {
   var copy=(LaunchCommand)MemberwiseClone();
   copy.ForwardAudio=enabled;
   return copy;
  }
  public static LaunchCommand ForAppWindow(string transport,string package,string appLabel,bool forwardAudio=false) {
   // Keep Android layout stable when the Windows window is resized.
   var command=new LaunchCommand {
    Transport=transport,Package=package,ForwardAudio=forwardAudio,
    Plan=ScrcpyLaunchPlan.CreateWithMainDisplayGeometry(transport,package)
   };
   var title=new System.Text.StringBuilder();
   if(appLabel!=null) foreach(char c in appLabel) {
    if(Char.IsControl(c)||CharUnicodeInfo.GetUnicodeCategory(c)==UnicodeCategory.Format) continue;
    if(title.Length==120) break;
    title.Append(c);
   }
   if(title.Length>0&&Char.IsHighSurrogate(title[title.Length-1]))title.Length--;
   var clean=title.ToString().Trim();
   command.WindowTitle=String.IsNullOrWhiteSpace(clean)?package:clean;
   return command;
  }
  internal static LaunchCommand ForAdaptiveAppWindow(string transport,string package,string appLabel,
      (int Width,int Height,int Dpi) geometry,int desktopWidth,int desktopHeight,bool forwardAudio=false) {
   var command=ForAppWindow(transport,package,appLabel,forwardAudio);
   command.Plan=ScrcpyLaunchPlan.CreateAdaptive(transport,package,geometry,desktopWidth,desktopHeight);
   return command;
  }
  public static LaunchCommand Parse(string[] args) {
   if(args==null||args.Length<1||args[0]!="launch")throw new ArgumentException("Expected launch command");
   // A desktop-sized initial virtual display avoids shrinking a 1080x1920
   // display into the first window before flex-display receives a resize.
   string transport=null,package=null;int width=540,height=960,dpi=160;bool flex=true,ime=false;
   var seen=new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
   for(int i=1;i<args.Length;i++) {
    string option=args[i];if(option==null||!seen.Add(option))throw new ArgumentException("Duplicate or invalid launch option");
    if(option=="--flex-display"||option=="--no-flex-display"){
     if(seen.Contains(option=="--flex-display"?"--no-flex-display":"--flex-display"))throw new ArgumentException("Conflicting display options");
     flex=option=="--flex-display";continue;
    }
    if(option=="--ime"){ime=true;continue;}
    if(option!="--serial"&&option!="--package"&&option!="--width"&&option!="--height"&&option!="--dpi")throw new ArgumentException("Unknown launch option");
    if(++i>=args.Length||args[i]==null||args[i].StartsWith("--",StringComparison.Ordinal))throw new ArgumentException("Missing launch option value");
    string value=args[i];int parsed;
    if(option=="--serial")transport=value;else if(option=="--package")package=value;
    else {if(!Int32.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out parsed))throw new ArgumentException("Invalid numeric launch option");if(option=="--width")width=parsed;else if(option=="--height")height=parsed;else dpi=parsed;}
   }
   var plan=ScrcpyLaunchPlan.Create(transport,package,width,height,dpi,flex,ime);
   return new LaunchCommand{Transport=transport,Package=package,ImeMode=ime,Plan=plan};
  }
 }
}
