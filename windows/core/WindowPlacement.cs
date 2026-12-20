using System;
using System.Collections.Generic;
namespace Wea.Core {
 public sealed class ScreenWorkArea {
  public readonly int Left,Top,Width,Height;
  public ScreenWorkArea(int left,int top,int width,int height){
   if(width<100||height<100)throw new ArgumentOutOfRangeException("width","Work area is too small");
   long right=(long)left+width,bottom=(long)top+height;if(right>Int32.MaxValue || bottom>Int32.MaxValue)throw new ArgumentOutOfRangeException("left","Work area overflow");
   Left=left;Top=top;Width=width;Height=height;
  }
 }
 public static class WindowPlacement {
  // Screens are supplied by the platform at restore time; no assumption that
  // their previous coordinates or monitor order still exist.
  public static RememberedWindowState EnsureVisible(RememberedWindowState saved,IList<ScreenWorkArea> screens,int primaryIndex){
   if(saved==null)throw new ArgumentNullException("saved");if(screens==null||screens.Count==0)throw new ArgumentException("No monitor work areas");if(primaryIndex<0||primaryIndex>=screens.Count)throw new ArgumentOutOfRangeException("primaryIndex");
   foreach(var screen in screens){if(screen==null)throw new ArgumentException("Null monitor work area");long right=Math.Min((long)saved.Left+saved.Width,(long)screen.Left+screen.Width);long bottom=Math.Min((long)saved.Top+saved.Height,(long)screen.Top+screen.Height);long left=Math.Max((long)saved.Left,screen.Left);long top=Math.Max((long)saved.Top,screen.Top);long titleBottom=Math.Min((long)saved.Top+Math.Min(48,saved.Height),(long)screen.Top+screen.Height);long titleTop=Math.Max((long)saved.Top,screen.Top);if(right-left>=64 && bottom-top>=64 && titleBottom-titleTop>=24)return saved;}
   var target=screens[primaryIndex];int width=Math.Min(saved.Width,target.Width),height=Math.Min(saved.Height,target.Height);
   int x=checked((int)((long)target.Left+(target.Width-width)/2));int y=checked((int)((long)target.Top+(target.Height-height)/2));
   return new RememberedWindowState(x,y,width,height);
  }
 }
}
