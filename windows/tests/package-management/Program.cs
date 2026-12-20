using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Wea.App;
using Wea.Core;

int passes=0;
void Check(bool success,string title)
{
    if(!success)throw new InvalidOperationException(title);
    passes++;
    Console.WriteLine("PASS "+title);
}
void Reject<T>(Action action,string title) where T:Exception
{
    bool rejected=false;
    try{action();}catch(T){rejected=true;}
    Check(rejected,title);
}
var data=AndroidPackageActions.GetCatalog(cmd=>cmd switch {
    AndroidPackageActions.ListInstalled=>"package:org.example.app\npackage:com.android.settings\npackage:com.google.android.youtube\npackage:org.wea.companion\n",
    AndroidPackageActions.ListSystem=>"package:com.android.settings\npackage:com.google.android.youtube\npackage:com.google.android.videos\n",
    AndroidPackageActions.ListDisabled=>"package:org.example.app\n",
    _=>throw new InvalidOperationException()
});
var user=data.Single(p=>p.Name=="org.example.app");
var settings=data.Single(p=>p.Name=="com.android.settings");
var preload=data.Single(p=>p.Name=="com.google.android.youtube");
var removed=data.Single(p=>p.Name=="com.google.android.videos");
var companion=data.Single(p=>p.Name=="org.wea.companion");
Check(AndroidPackageActions.OfferedChanges(user).SequenceEqual(new[]{PackageChange.Uninstall,PackageChange.KeepData}),
    "ordinary app row offers uninstall and keep-data uninstall only");
Check(AndroidPackageActions.OfferedChanges(preload).SequenceEqual(new[]{PackageChange.RemovePreinstalled}) &&
    AndroidPackageActions.OfferedChanges(removed).SequenceEqual(new[]{PackageChange.RestorePreinstalled}),
    "safe system rows show only their actual remove or restore action");
Check(AndroidPackageActions.OfferedChanges(settings).Length==0 &&
    AndroidPackageActions.OfferedChanges(companion).Length==0,"protected app rows show no destructive menu items");
Check(user.Installed&&!user.System&&user.Disabled,"classifies disabled user app independently");
Check(removed.System&&!removed.Installed,"classifies removed system app from the system inventory");
Check(AndroidPackageActions.PackageCommand(user,PackageChange.Uninstall)=="pm uninstall --user 0 org.example.app","ordinary uninstall is scoped to user 0");
Check(AndroidPackageActions.PackageCommand(user,PackageChange.KeepData)=="pm uninstall -k --user 0 org.example.app","retain data is explicit, user 0 only");
Check(AndroidPackageActions.PackageCommand(preload,PackageChange.RemovePreinstalled)=="pm uninstall --user 0 com.google.android.youtube","known safe preload is removable only per user");
Check(AndroidPackageActions.PackageCommand(removed,PackageChange.RestorePreinstalled)=="cmd package install-existing --user 0 com.google.android.videos","restores only existing safe preload for user 0");
Check(!AndroidPackageActions.CanChange(preload,PackageChange.Uninstall) && !AndroidPackageActions.CanChange(preload,PackageChange.KeepData),"preload cannot use a user-app removal action");
Check(!AndroidPackageActions.CanChange(settings,PackageChange.RemovePreinstalled) && !AndroidPackageActions.CanChange(companion,PackageChange.Uninstall),"settings and WEA companion cannot be removed");
Check(!AndroidPackageActions.CanChange(preload with {Name="vendor.example.unknown"},PackageChange.RemovePreinstalled),"unknown OEM system package stays protected");
Check(!AndroidPackageActions.CanChange(user with {Name="org.example.app;id"},PackageChange.Uninstall),"untrusted shell syntax is refused");
Check(!AndroidPackageActions.CanChange(user with {System=true},PackageChange.KeepData),"stale user classification cannot authorize removal");
Reject<InvalidDataException>(()=>AndroidPackageActions.ParsePackages("Error: no such user"),"malformed inventory never maps to an empty device");
var exact=AndroidPackageActions.Recheck(user.Name,c=>c.StartsWith(AndroidPackageActions.ListSystem)
    ? "package:org.example.app.original\n" : "package:org.example.app.original\n");
Check(!exact.Installed&&!exact.System,"substring match does not authorize an exact package");
Check(AndroidPackageActions.InstallCommand(PackageChange.Install,600)=="cmd package install -R --user 0 -S 600 -","fresh install disallows replacement even on Android versions that replace by default");
Check(AndroidPackageActions.InstallCommand(PackageChange.Update,600)=="cmd package install -r --user 0 -S 600 -","update does not bypass downgrade or signature checks");
Reject<ArgumentOutOfRangeException>(()=>AndroidPackageActions.InstallCommand(PackageChange.Update,long.MaxValue),"APK limit prevents unbounded payloads");
Check(!AndroidPackageActions.HasSuccessReceipt(PackageChange.Uninstall,user.Name,0,"Failure [DELETE_FAILED_INTERNAL_ERROR]"),"success requires explicit PM receipt plus zero exit");
Check(AndroidPackageActions.HasSuccessReceipt(PackageChange.RestorePreinstalled,removed.Name,0,"Package com.google.android.videos installed for user: 0\n"),"restore requires exact package and user receipt");
Check(AndroidPackageActions.FailureCode("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: device detail]", "")=="INSTALL_FAILED_UPDATE_INCOMPATIBLE","only symbolic Android failure code reaches UI");

static string Request(Stream stream)
{
    byte[] header=new byte[4];stream.ReadExactly(header);
    var data=new byte[Convert.ToInt32(Encoding.ASCII.GetString(header),16)];stream.ReadExactly(data);
    return Encoding.ASCII.GetString(data);
}
static void Frame(Stream stream,byte id,byte[] body)
{
    byte[] h=new byte[5];h[0]=id;BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(1),body.Length);
    stream.Write(h);stream.Write(body);
}
async Task<T> WithLocalFixture<T>(Action<NetworkStream> peer, Func<int,T> client)
{
    using var listener=new TcpListener(IPAddress.Loopback,0);
    listener.Start();
    var work=Task.Run(()=>{
        using var c=listener.AcceptTcpClient();
        using var s=c.GetStream();
        s.ReadTimeout=3500;s.WriteTimeout=3500;peer(s);
    });
    try{return client(((IPEndPoint)listener.LocalEndpoint).Port);}
    finally{await work.WaitAsync(TimeSpan.FromSeconds(6));}
}
var input=Enumerable.Range(0,41000).Select(n=>(byte)(n%253)).ToArray();
var installed=await WithLocalFixture(s=>{
    if(Request(s)!="host:transport-id:17")throw new Exception("Wrong transport.");
    s.Write("OKAY"u8);
    if(Request(s)!="shell,v2,raw:cmd package install -R --user 0 -S 41000 -")throw new Exception("Wrong command.");
    s.Write("OKAY"u8);
    using var actual=new MemoryStream();
    for(;;){
       var h=new byte[5];s.ReadExactly(h);
       int n=BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(1));
       if(h[0]==4&&n==0)break;
       if(h[0]!=0||n<1||n>8192)throw new Exception("Unexpected stdin frame.");
       var part=new byte[n];s.ReadExactly(part);actual.Write(part);
    }
    if(!actual.ToArray().SequenceEqual(input))throw new Exception("Input bytes changed.");
    Frame(s,1,"Success\n"u8.ToArray());Frame(s,3,new byte[]{0});
}, port=>AdbHostDiscovery.RunPackageShell("17",AndroidPackageActions.InstallCommand(PackageChange.Install,input.Length),
    ()=>true,new MemoryStream(input),port));
Check(installed.Code==0&&installed.Stdout.Trim()=="Success","only exact transport receives all APK bytes and exit receipt");
var blocked = await WithLocalFixture(s=>{
    if(Request(s)!="host:transport-id:18")throw new Exception("Wrong transport.");
    s.Write("OKAY"u8);
    if(s.ReadByte()!=-1)throw new Exception("Changed target received a package command.");
},port=>{
    int checks=0;
    try{
        AdbHostDiscovery.RunPackageShell("18","pm uninstall --user 0 org.example.app",()=>++checks==1,null,port);
        return false;
    }catch(InvalidOperationException){return checks==2;}
});
Check(blocked,"changing target after transport acquisition sends no mutation");
var failure=await WithLocalFixture(s=>{
    if(Request(s)!="host:transport-id:18")throw new Exception("Wrong transport.");
    s.Write("OKAY"u8);
    if(Request(s)!="shell,v2,raw:pm uninstall --user 0 org.example.app")throw new Exception("Wrong command.");
    s.Write("OKAY"u8);Frame(s,2,"Failure [DELETE_FAILED_INTERNAL_ERROR]"u8.ToArray());Frame(s,3,new byte[]{1});
    if(s.ReadByte()!=-1)throw new Exception("Failure was followed by another request.");
},port=>AdbHostDiscovery.RunPackageShell("18","pm uninstall --user 0 org.example.app",()=>true,null,port));
Check(failure.Code==1&&!AndroidPackageActions.HasSuccessReceipt(PackageChange.Uninstall,user.Name,failure.Code,failure.Stdout),"structured Android refusal is reported without replay");
Console.WriteLine($"Package management: {passes} offline checks passed.");
