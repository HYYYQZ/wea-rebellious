import java.io.*;
import java.net.*;
import java.security.*;
import java.security.cert.CertificateFactory;
import java.util.Base64;
import javax.net.ssl.*;

// JVM-only surrogate for the Android peer. All input keys are disposable fixture keys.
class PairingJssePeer {
    public static void main(String[] args) throws Exception {
        var console = new BufferedReader(new InputStreamReader(System.in));
        var identity = KeyStore.getInstance("PKCS12");
        char[] password = "wea-fixture".toCharArray();
        identity.load(new ByteArrayInputStream(Base64.getDecoder().decode(console.readLine())), password);
        var keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm());
        keys.init(identity, password);
        var trust = KeyStore.getInstance(KeyStore.getDefaultType());
        trust.load(null, null);
        var cert = CertificateFactory.getInstance("X.509").generateCertificate(
            new ByteArrayInputStream(Base64.getDecoder().decode(console.readLine())));
        trust.setCertificateEntry("fixture-host", cert);
        var trustManagers = TrustManagerFactory.getInstance(TrustManagerFactory.getDefaultAlgorithm());
        trustManagers.init(trust);
        var tls = SSLContext.getInstance("TLSv1.2");
        tls.init(keys.getKeyManagers(), trustManagers.getTrustManagers(), null);
        int port = Integer.parseInt(args[0]);
        try (var raw = new Socket()) {
            raw.connect(new InetSocketAddress("127.0.0.1", port), 5000);
            try (var socket = (SSLSocket) tls.getSocketFactory().createSocket(raw, "wea-fixture.invalid", port, true)) {
                socket.setSoTimeout(8000);
                var params = socket.getSSLParameters();
                params.setEndpointIdentificationAlgorithm("HTTPS");
                socket.setSSLParameters(params);
                socket.startHandshake();
                int mode = socket.getInputStream().read();
                if (mode != 0x52 && mode != 0x53) throw new IOException("Missing READY");
                System.out.println("READY");
                String action = console.readLine();
                if (mode == 0x53) {
                    boolean save = "save-config".equals(action);
                    if (!save && !"refuse-config".equals(action)) throw new IOException("Invalid fixture action");
                    var input = new DataInputStream(socket.getInputStream());
                    var output = socket.getOutputStream();
                    output.write(0x41);
                    output.flush();
                    int length = input.readInt();
                    if (length < 1 || length > 4096) throw new IOException("Invalid fixture config length");
                    byte[] data = new byte[length];
                    input.readFully(data);
                    String json = new String(data, java.nio.charset.StandardCharsets.UTF_8);
                    // Fixed synthetic fixture, not Android's JSON codec or disk storage.
                    if (!json.equals("{\"version\":1,\"brokerHost\":\"127.0.0.1\",\"brokerPort\":60123,"
                            + "\"deviceId\":\"9ee66527-207d-4e16-95d1-31a53207f52d\","
                            + "\"username\":\"fixture\",\"password\":\"synthetic-only\"}"))
                        throw new IOException("Config fields do not match fixture");
                    output.write(save ? 0x59 : 0x4e);
                    output.flush();
                    if (input.read() != -1) throw new IOException("Unexpected second frame");
                    System.out.println(save ? "CONFIG_SAVED" : "CONFIG_REFUSED");
                    return;
                }
                switch (action) {
                    case "disconnect": return;
                    case "cancel":
                        socket.getOutputStream().write(0x43);
                        socket.getOutputStream().flush();
                        if (socket.getInputStream().read() != -1) throw new IOException("Unexpected delivery on cancel");
                        System.out.println("CANCELLED");
                        return;
                    case "approve":
                        socket.getOutputStream().write(0x41);
                        socket.getOutputStream().flush();
                        if (socket.getInputStream().read() != 0x57 || socket.getInputStream().read() != -1)
                            throw new IOException("Expected exactly one synthetic marker");
                        System.out.println("DELIVERED");
                        return;
                    default: throw new IOException("Unexpected fixture action");
                }
            }
        } catch (SSLHandshakeException ex) {
            System.out.println("CERTIFICATE_REJECTED");
        }
    }
}
