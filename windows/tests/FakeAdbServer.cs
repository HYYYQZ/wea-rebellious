using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
class FakeAdbServer {
 static int Main(string[] args) {
  if(args.Length!=4 || args[0]!="-L" || !args[1].StartsWith("tcp:") || args[2]!="server" || args[3]!="nodaemon")return 2;
  int port;if(!Int32.TryParse(args[1].Substring(4),out port)||port==5037||port<1024||port>65535)return 3;
  using(var watchdog=new Timer(delegate{Environment.Exit(4);},null,8000,Timeout.Infinite)) {
   var listener=new TcpListener(IPAddress.Loopback,port);try{listener.Start();using(var c=listener.AcceptTcpClient())using(var s=c.GetStream()){
    s.ReadTimeout=3000;byte[] expected=Encoding.ASCII.GetBytes("000ehost:devices-l");byte[] actual=new byte[expected.Length];int n=0;while(n<actual.Length){int x=s.Read(actual,n,actual.Length-n);if(x==0)return 5;n+=x;}for(int i=0;i<n;i++)if(expected[i]!=actual[i])return 6;byte[] reply=Encoding.ASCII.GetBytes("OKAY0000");s.Write(reply,0,reply.Length);s.Flush();return 0;
   }}finally{listener.Stop();}
  }
 }
}
