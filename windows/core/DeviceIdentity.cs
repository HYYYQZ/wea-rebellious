using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Wea.Core {
 // Logical identities can be serialized; transport bindings remain session-only. A binding
 // must only be made after explicit user
 // confirmation or a future authenticated companion handshake. It never infers
 // identity from model, IP, transport id or unverified serial numbers.
 public sealed class DeviceIdentityRegistry {
  private readonly HashSet<Guid> devices = new HashSet<Guid>();
  private readonly Dictionary<string, Guid> bindings = new Dictionary<string, Guid>(StringComparer.Ordinal);
  public Guid CreateDevice() { if(devices.Count>=MaxDevices)throw new InvalidOperationException("Device limit reached");Guid id=Guid.NewGuid(); devices.Add(id); return id; }
  // Restore only a previously persisted logical identity; transport bindings remain session-only.
  public void RestoreDevice(Guid deviceId) { if(deviceId==Guid.Empty)throw new ArgumentException("Device identity required",nameof(deviceId));if(!devices.Contains(deviceId)&&devices.Count>=MaxDevices)throw new InvalidOperationException("Device limit reached");devices.Add(deviceId); }
  const int MaxDevices=4096;
  static readonly byte[] Magic={0x57,0x45,0x41,0x01};
  // Versioned snapshot includes only IDs, never transport addresses or pairing secrets.
  // Caller is responsible for atomic, permission-restricted storage and backup.
  public void WriteSnapshot(Stream stream) {
   if(stream==null || !stream.CanWrite)throw new ArgumentException("Writable stream required");
   var ids=new List<Guid>(devices);ids.Sort();
   using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)) {writer.Write(Magic);writer.Write(ids.Count);foreach(var id in ids)writer.Write(id.ToByteArray());writer.Flush();}
  }
  public static DeviceIdentityRegistry ReadSnapshot(Stream stream) {
   if(stream==null || !stream.CanRead)throw new ArgumentException("Readable stream required");
   var candidate=new DeviceIdentityRegistry();
   using(var reader=new BinaryReader(stream,Encoding.UTF8,true)) {
    var magic=reader.ReadBytes(Magic.Length);if(magic.Length!=Magic.Length)throw new InvalidDataException("Truncated identity snapshot");
    for(int i=0;i<Magic.Length;i++)if(magic[i]!=Magic[i])throw new InvalidDataException("Unsupported identity snapshot");
    int count;try{count=reader.ReadInt32();}catch(EndOfStreamException){throw new InvalidDataException("Truncated identity snapshot");}
    if(count<0 || count>MaxDevices)throw new InvalidDataException("Invalid identity count");
    for(int i=0;i<count;i++){byte[] bytes=reader.ReadBytes(16);if(bytes.Length!=16)throw new InvalidDataException("Truncated device identity");var id=new Guid(bytes);if(id==Guid.Empty || !candidate.devices.Add(id))throw new InvalidDataException("Invalid or duplicate identity");}
    if(stream.ReadByte()!=-1)throw new InvalidDataException("Unexpected trailing data");
   }
   return candidate;
  }
  public void BindConfirmed(string transport, Guid deviceId) {
   ValidateTransport(transport);
   if (!devices.Contains(deviceId)) throw new ArgumentException("Unknown device identity");
   Guid existing;
   if (bindings.TryGetValue(transport,out existing) && existing!=deviceId)
    throw new InvalidOperationException("Transport already belongs to another device; explicit unbinding is required");
   bindings[transport]=deviceId;
  }
  public bool TryResolve(string transport, out Guid deviceId) { ValidateTransport(transport); return bindings.TryGetValue(transport,out deviceId); }
  // End a discovery generation before resolving new connections; addresses can be reused.
  public void ClearTransportBindings() { bindings.Clear(); }
  public bool ForgetTransport(string transport) { ValidateTransport(transport); return bindings.Remove(transport); }
  public bool ForgetDevice(Guid deviceId) { foreach(Guid bound in bindings.Values)if(bound==deviceId)throw new InvalidOperationException("Device still has transport bindings");return devices.Remove(deviceId); }
  public List<string> GetTransports(Guid deviceId) {
   if (!devices.Contains(deviceId)) throw new ArgumentException("Unknown device identity");
   var result=new List<string>(); foreach(var entry in bindings) if(entry.Value==deviceId) result.Add(entry.Key); result.Sort(StringComparer.Ordinal); return result;
  }
  static void ValidateTransport(string value) { if(String.IsNullOrWhiteSpace(value) || value.Length>512) throw new ArgumentException("Invalid transport"); foreach(char c in value) if(Char.IsControl(c) || Char.IsWhiteSpace(c)) throw new ArgumentException("Invalid transport"); }
 }
}
