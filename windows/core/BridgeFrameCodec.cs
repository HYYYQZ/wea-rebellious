using System;
using System.IO;
using System.Text;
namespace Wea.Core {
 // Wire framing only. Authentication, JSON validation, versions and commands
 // belong to the bridge protocol layer and are not provided by this type.
 public static class BridgeFrameCodec {
  public const int MaxPayloadBytes=1024*1024;
  static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
  public static void Write(Stream stream,string message){
   if(stream==null || !stream.CanWrite)throw new ArgumentException("Writable stream required");if(message==null)throw new ArgumentNullException("message");
   int size=Utf8.GetByteCount(message);if(size==0||size>MaxPayloadBytes)throw new InvalidDataException("Invalid frame size");byte[] data=Utf8.GetBytes(message);
   int n=data.Length;byte[] prefix={(byte)(n>>24),(byte)(n>>16),(byte)(n>>8),(byte)n};stream.Write(prefix,0,4);stream.Write(data,0,n);stream.Flush();
  }
  // Returns null only on clean EOF before any header byte; partial frames fail.
  public static string Read(Stream stream){
   if(stream==null || !stream.CanRead)throw new ArgumentException("Readable stream required");
   int first=stream.ReadByte();if(first<0)return null;byte[] rest=ReadExactly(stream,3);
   long n=((long)first<<24)|((long)rest[0]<<16)|((long)rest[1]<<8)|rest[2];if(n<=0||n>MaxPayloadBytes)throw new InvalidDataException("Invalid frame size");
   try{return Utf8.GetString(ReadExactly(stream,(int)n));}catch(DecoderFallbackException ex){throw new InvalidDataException("Frame is not valid UTF-8",ex);}
  }
  static byte[] ReadExactly(Stream stream,int length){byte[] data=new byte[length];int done=0;while(done<length){int count=stream.Read(data,done,length-done);if(count<=0)throw new EndOfStreamException("Truncated frame");done+=count;}return data;}
 }
}
