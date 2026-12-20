using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Wea.Notification.Ipc;

static class Tests
{
 static int checks;
 static void Check(bool ok,string reason){checks++;if(!ok)throw new Exception(reason);}
 static async Task Main(string[] args)
 {
  if(args.Length==3 && args[0]=="peer"){using var peer=new NamedPipeClientStream(".",args[1],PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Impersonation);using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));await peer.ConnectAsync(deadline.Token);if(WindowsServiceObservation.PipeServerProcessId(peer)!=uint.Parse(args[2]))throw new Exception("wrong remote pipe server PID");await peer.WriteAsync(new byte[]{0x31},deadline.Token);return;}
  using var identity=WindowsIdentity.GetCurrent();var user=identity.User ?? throw new Exception("No user SID");int session=Process.GetCurrentProcess().SessionId;
  Check(session>0,"fixture must run in an interactive user session");string name="wea-ipc-test-"+Guid.NewGuid().ToString("N");
  using var server=LocalSessionPipe.Create(name,user,user);
  bool exclusive=false;try{using var second=LocalSessionPipe.Create(name,user,user);}catch(IOException){exclusive=true;}catch(UnauthorizedAccessException){exclusive=true;}Check(exclusive,"existing pipe name not exclusive");
  var rules=server.GetAccessControl().GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
  var network=new SecurityIdentifier(WellKnownSidType.NetworkSid,null);Check(rules.Any(r=>r.IdentityReference.Equals(network) && r.AccessControlType==AccessControlType.Deny && (r.PipeAccessRights & PipeAccessRights.ReadWrite)==PipeAccessRights.ReadWrite),"network deny missing");
  Check(server.GetAccessControl().AreAccessRulesProtected,"inherited access rules remain enabled");
  var otherUser=new SecurityIdentifier("S-1-5-21-101-102-103-1101");string aclName="wea-ipc-test-"+Guid.NewGuid().ToString("N");using var aclServer=LocalSessionPipe.Create(aclName,user,otherUser);
  var otherRules=aclServer.GetAccessControl().GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<PipeAccessRule>().Where(r=>r.IdentityReference.Equals(otherUser)&&r.AccessControlType==AccessControlType.Allow).ToList();
  Check(otherRules.Count==1 && (otherRules[0].PipeAccessRights & PipeAccessRights.ReadWrite)==PipeAccessRights.ReadWrite && (otherRules[0].PipeAccessRights & (PipeAccessRights.CreateNewInstance|PipeAccessRights.ChangePermissions|PipeAccessRights.TakeOwnership))==0,"user ACL grants elevated pipe rights");
  Check(!LocalSessionPipe.IsAuthorizedPeer(server,user,session),"unconnected peer accepted");
  using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(5));var waiting=server.WaitForConnectionAsync(cts.Token);
  using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Impersonation);
  bool noConnection=false;try{WindowsServiceObservation.PipeServerProcessId(client);}catch(InvalidOperationException){noConnection=true;}Check(noConnection,"unconnected pipe identity accepted");
  await client.ConnectAsync(cts.Token);await waiting;
  Check(LocalSessionPipe.IsAuthorizedPeer(server,user,session),"same user/session rejected");
  Check(WindowsServiceObservation.PipeServerProcessId(client)==(uint)Environment.ProcessId,"pipe server PID mismatch");
  Check(WindowsServiceObservation.Query("WEA-absent-test-"+Guid.NewGuid().ToString("N"))==null,"missing service classification");
  var eventlog=WindowsServiceObservation.Query("EventLog");Check(eventlog!=null && Enum.IsDefined(eventlog.State),"SCM read-only status unavailable");
  var eventConfig=WindowsServiceObservation.QueryConfiguration("EventLog");Check(eventConfig!=null && eventConfig.ServiceType!=0 && eventConfig.BinaryCommandLine.Length>0,"SCM read-only configuration unavailable");
  Check(eventConfig!.ToString()=="ServiceConfigurationObservation([redacted])","service configuration must not stringify secrets");
  Check(WindowsServiceObservation.QueryConfiguration("WEA-absent-test-"+Guid.NewGuid().ToString("N"))==null,"missing service configuration classification");
  bool invalidConfig=false;try{WindowsServiceObservation.QueryConfiguration("invalid/name");}catch(ArgumentException){invalidConfig=true;}Check(invalidConfig,"invalid SCM configuration name accepted");
  var readBounded=typeof(WindowsServiceObservation).GetMethod("ReadBoundedUnicode",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;IntPtr buffer=System.Runtime.InteropServices.Marshal.AllocHGlobal(8);
  try{for(int k=0;k<8;k++)System.Runtime.InteropServices.Marshal.WriteByte(buffer,k,0x41);bool outOfRange=false,unterminated=false,misaligned=false;
   try{readBounded.Invoke(null,new object[]{buffer,(uint)8,IntPtr.Add(buffer,8)});}catch(System.Reflection.TargetInvocationException e) when(e.InnerException is InvalidDataException){outOfRange=true;}
   try{readBounded.Invoke(null,new object[]{buffer,(uint)8,buffer});}catch(System.Reflection.TargetInvocationException e) when(e.InnerException is InvalidDataException){unterminated=true;}
   try{readBounded.Invoke(null,new object[]{buffer,(uint)8,IntPtr.Add(buffer,1)});}catch(System.Reflection.TargetInvocationException e) when(e.InnerException is InvalidDataException){misaligned=true;}
   Check(outOfRange&&unterminated&&misaligned,"SCM string buffer bounds");
  }finally{System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);}
  bool invalidName=false;try{WindowsServiceObservation.Query("invalid/name");}catch(ArgumentException){invalidName=true;}Check(invalidName,"invalid SCM name accepted");
  Check(!LocalSessionPipe.IsAuthorizedPeer(server,user,session+1),"wrong session accepted");
  var different=new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid,null);Check(!LocalSessionPipe.IsAuthorizedPeer(server,different,session),"different SID accepted");
  Check(!LocalSessionPipe.IsAuthorizedPeer(server,user,-1),"negative session accepted");
  var payload=new byte[]{0x11,0x22};await client.WriteAsync(payload,cts.Token);var received=new byte[2];await server.ReadExactlyAsync(received,cts.Token);Check(received.SequenceEqual(payload),"authenticated test payload");
  bool rejected=false;try{using var bad=LocalSessionPipe.Create("bad/name",user,user);}catch(ArgumentException){rejected=true;}Check(rejected,"unsafe name accepted");
  rejected=false;try{using var bad=LocalSessionPipe.Create("any",user,new SecurityIdentifier(WellKnownSidType.WorldSid,null));}catch(ArgumentException){rejected=true;}Check(rejected,"world SID accepted");
  Check(!LocalSessionPipe.IsAuthorizedPeer(server,user,0),"session zero accepted");
  string name2="wea-ipc-test-"+Guid.NewGuid().ToString("N");using var server2=LocalSessionPipe.Create(name2,user,user);using var deadline2=new CancellationTokenSource(TimeSpan.FromSeconds(8));
  var processPath=Environment.ProcessPath ?? throw new Exception("No test executable");var start=new ProcessStartInfo(processPath){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
  if(Path.GetFileNameWithoutExtension(processPath).Equals("dotnet",StringComparison.OrdinalIgnoreCase))start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);start.ArgumentList.Add("peer");start.ArgumentList.Add(name2);start.ArgumentList.Add(Environment.ProcessId.ToString());
  var accepted=LocalSessionPipe.AcceptAuthorizedAsync(server2,user,session,deadline2.Token);using var child=Process.Start(start) ?? throw new Exception("Could not start test peer");try{Check(await accepted,"same-user separate process rejected");var byteIn=new byte[1];await server2.ReadExactlyAsync(byteIn,deadline2.Token);Check(byteIn[0]==0x31,"separate peer data mismatch");await child.WaitForExitAsync(deadline2.Token);Check(child.ExitCode==0,"test peer failed");}finally{if(!child.HasExited){child.Kill();await child.WaitForExitAsync();}}
  string badName="wea-ipc-test-"+Guid.NewGuid().ToString("N");using var mismatch=LocalSessionPipe.Create(badName,user,user);using var deniedClient=new NamedPipeClientStream(".",badName,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Impersonation);using var deadline3=new CancellationTokenSource(TimeSpan.FromSeconds(5));var reject=LocalSessionPipe.AcceptAuthorizedAsync(mismatch,user,session+1,deadline3.Token);await deniedClient.ConnectAsync(deadline3.Token);Check(!await reject && !mismatch.IsConnected,"mismatched session must be disconnected");
  string cancelName="wea-ipc-test-"+Guid.NewGuid().ToString("N");using var canceled=LocalSessionPipe.Create(cancelName,user,user);using var cancelSource=new CancellationTokenSource();cancelSource.Cancel();bool canceledOk=false;try{await LocalSessionPipe.AcceptAuthorizedAsync(canceled,user,session,cancelSource.Token);}catch(OperationCanceledException){canceledOk=true;}Check(canceledOk && !canceled.IsConnected,"canceled accept must close pipe");
  rejected=false;try{using var bad=LocalSessionPipe.Create("any2",new SecurityIdentifier(WellKnownSidType.WorldSid,null),user);}catch(ArgumentException){rejected=true;}Check(rejected,"world service SID accepted");
  rejected=false;try{using var bad=LocalSessionPipe.Create("any3",user,new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null));}catch(ArgumentException){rejected=true;}Check(rejected,"system target user SID accepted");
  rejected=false;try{using var bad=LocalSessionPipe.Create("any4",new SecurityIdentifier("S-1-5-21-101-102-103-1101"),user);}catch(ArgumentException){rejected=true;}Check(rejected,"unowned service principal accepted");
  Console.WriteLine($"PASS: {checks} local pipe isolation checks");
 }
}
