using System;
namespace Wea.Core {
 // User defaults and remembered runtime window state are deliberately separate.
 public sealed class AppProfileOverrides {
  public int? Width,Height,Dpi;
  public bool? DynamicResolution,RememberSize,RememberPosition,ReuseWindow;
 }
 public sealed class ResolvedAppProfile {
  public int Width {get;private set;} public int Height {get;private set;} public int Dpi {get;private set;}
  public bool DynamicResolution {get;private set;} public bool RememberSize {get;private set;} public bool RememberPosition {get;private set;} public bool ReuseWindow {get;private set;}
  public ResolvedAppProfile(int width,int height,int dpi,bool dynamicResolution,bool rememberSize,bool rememberPosition,bool reuseWindow){
   if(width<100 || width>8192)throw new ArgumentOutOfRangeException("width");if(height<100 || height>8192)throw new ArgumentOutOfRangeException("height");if(dpi<72 || dpi>1000)throw new ArgumentOutOfRangeException("dpi");
   Width=width;Height=height;Dpi=dpi;DynamicResolution=dynamicResolution;RememberSize=rememberSize;RememberPosition=rememberPosition;ReuseWindow=reuseWindow;
  }
  public ResolvedAppProfile WithOverrides(AppProfileOverrides o){
   if(o==null)return this;
   return new ResolvedAppProfile(o.Width??Width,o.Height??Height,o.Dpi??Dpi,o.DynamicResolution??DynamicResolution,o.RememberSize??RememberSize,o.RememberPosition??RememberPosition,o.ReuseWindow??ReuseWindow);
  }
  public ScrcpyLaunchPlan CreateLaunchPlan(string transport,string packageName){return ScrcpyLaunchPlan.Create(transport,packageName,Width,Height,Dpi,DynamicResolution);}
 }
 // Runtime state is not silently written back to user defaults.
 public sealed class RememberedWindowState {
  public readonly int Left,Top,Width,Height;
  public RememberedWindowState(int left,int top,int width,int height){if(width<100||width>8192)throw new ArgumentOutOfRangeException("width");if(height<100||height>8192)throw new ArgumentOutOfRangeException("height");Left=left;Top=top;Width=width;Height=height;}
 }
}
