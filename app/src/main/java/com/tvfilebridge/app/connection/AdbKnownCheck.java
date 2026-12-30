package com.tvfilebridge.app.connection;

import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.GeneralSecurityException;
import java.security.KeyFactory;
import java.security.PrivateKey;
import java.security.Signature;
import java.security.spec.PKCS8EncodedKeySpec;
import java.util.Base64;

/**
 * Asks an ADB device "do you already know this key?" without ever prompting on
 * its screen. ADB sends a token to sign; a device that has allowed this key
 * before accepts the signature. The "Allow USB debugging?" dialog only appears
 * when a client goes on to send its public key, which this never does.
 */
public final class AdbKnownCheck {

    private static final int CNXN = 0x4e584e43;
    private static final int AUTH = 0x48545541;
    private static final int AUTH_TOKEN = 1;
    private static final int AUTH_SIGNATURE = 2;

    /** DigestInfo header for SHA-1: adbd treats the token as if it were already a SHA-1 digest. */
    private static final byte[] SHA1_PREFIX = {
        0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2b, 0x0e, 0x03, 0x02, 0x1a, 0x05, 0x00, 0x04, 0x14
    };

    private AdbKnownCheck() {}

    /** True if the device at host:port accepts the key, or asks for none. False on anything else. */
    public static boolean isKnown(String host, int port, String privateKeyPem, int timeoutMs) {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(host, port), timeoutMs);
            socket.setSoTimeout(timeoutMs);
            OutputStream out = socket.getOutputStream();
            DataInputStream in = new DataInputStream(socket.getInputStream());

            send(out, CNXN, 0x01000000, 4096, "host::\0".getBytes("UTF-8"));
            Message reply = read(in);
            if (reply.command == CNXN) return true;
            if (reply.command != AUTH || reply.arg0 != AUTH_TOKEN) return false;

            send(out, AUTH, AUTH_SIGNATURE, 0, sign(privateKeyPem, reply.payload));
            return read(in).command == CNXN;
        } catch (IOException | GeneralSecurityException | IllegalArgumentException e) {
            return false;
        }
    }

    private static byte[] sign(String pem, byte[] token) throws GeneralSecurityException {
        String base64 = pem.replaceAll("-----[^-]+-----", "").replaceAll("\\s", "");
        PrivateKey key = KeyFactory.getInstance("RSA")
            .generatePrivate(new PKCS8EncodedKeySpec(Base64.getDecoder().decode(base64)));
        Signature signature = Signature.getInstance("NONEwithRSA");
        signature.initSign(key);
        signature.update(SHA1_PREFIX);
        signature.update(token);
        return signature.sign();
    }

    private static final class Message {
        int command;
        int arg0;
        byte[] payload;
    }

    private static void send(OutputStream out, int command, int arg0, int arg1, byte[] payload) throws IOException {
        int checksum = 0;
        for (byte b : payload) checksum += b & 0xff;
        ByteBuffer buffer = ByteBuffer.allocate(24 + payload.length).order(ByteOrder.LITTLE_ENDIAN);
        buffer.putInt(command).putInt(arg0).putInt(arg1).putInt(payload.length).putInt(checksum).putInt(~command);
        buffer.put(payload);
        out.write(buffer.array());
        out.flush();
    }

    private static Message read(DataInputStream in) throws IOException {
        byte[] header = new byte[24];
        in.readFully(header);
        ByteBuffer buffer = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN);
        Message message = new Message();
        message.command = buffer.getInt();
        message.arg0 = buffer.getInt();
        buffer.getInt();
        int length = buffer.getInt();
        if (length < 0 || length > 1024 * 1024) throw new IOException("Not an ADB reply");
        message.payload = new byte[length];
        in.readFully(message.payload);
        return message;
    }
}
