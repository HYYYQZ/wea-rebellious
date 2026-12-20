using System;
using System.Text.Json;

namespace Wea.Core {
 internal static class MqttPairingPayload {
  internal static string Serialize(int port, Guid deviceId, string userName, string password) =>
   JsonSerializer.Serialize(Fields(port, deviceId, userName, password));
  internal static byte[] SerializeUtf8(int port, Guid deviceId, string userName, string password) =>
   JsonSerializer.SerializeToUtf8Bytes(Fields(port, deviceId, userName, password));

  private static object Fields(int port, Guid deviceId, string userName, string password) => new {
    version = 1, brokerHost = "127.0.0.1", brokerPort = port,
    deviceId = deviceId.ToString("D"), username = userName, password
   };
 }
}