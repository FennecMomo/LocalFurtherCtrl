package top.fennecmomo.localfurtherctrl;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import java.net.Socket;
import java.security.*;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.security.spec.ECGenParameterSpec;
import java.util.Locale;
import javax.net.ssl.*;

// Prove possession of the key advertised on Wi-Fi. No public CA or cloud lookup.
final class Identity extends X509ExtendedKeyManager {
    private static final String ALIAS = "lfc-client";
    private final PrivateKey key;
    private final X509Certificate[] chain;
    final String fingerprint;

    Identity() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (!store.containsAlias(ALIAS)) {
            KeyPairGenerator gen = KeyPairGenerator.getInstance("EC", "AndroidKeyStore");
            gen.initialize(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN)
                    .setAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))
                    .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256,
                            KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512).build());
            gen.generateKeyPair();
        }
        key = (PrivateKey)store.getKey(ALIAS, null);
        chain = new X509Certificate[]{(X509Certificate)store.getCertificate(ALIAS)};
        fingerprint = hash(chain[0]);
    }

    private static String hash(X509Certificate cert) throws CertificateException {
        try {
            StringBuilder result = new StringBuilder();
            for (byte b : MessageDigest.getInstance("SHA-256").digest(cert.getEncoded()))
                result.append(String.format(Locale.ROOT, "%02X", b & 255));
            return result.toString();
        } catch (NoSuchAlgorithmException e) { throw new CertificateException(e); }
    }

    SSLSocketFactory factory(String expected) throws GeneralSecurityException {
        SSLContext context = SSLContext.getInstance("TLS");
        X509TrustManager trust = new X509TrustManager() {
            public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            public void checkClientTrusted(X509Certificate[] c, String t) throws CertificateException {
                throw new CertificateException();
            }
            public void checkServerTrusted(X509Certificate[] c, String t) throws CertificateException {
                if (c == null || c.length == 0 || !expected.equalsIgnoreCase(hash(c[0])))
                    throw new CertificateException("设备身份已改变，请刷新后重试");
            }
        };
        context.init(new KeyManager[]{this}, new TrustManager[]{trust}, null);
        return context.getSocketFactory();
    }
    public PrivateKey getPrivateKey(String alias) { return ALIAS.equals(alias) ? key : null; }
    public X509Certificate[] getCertificateChain(String alias) { return ALIAS.equals(alias) ? chain.clone() : null; }
    public String chooseClientAlias(String[] types, Principal[] issuers, Socket socket) { return ALIAS; }
    public String chooseEngineClientAlias(String[] types, Principal[] issuers, SSLEngine engine) { return ALIAS; }
    public String[] getClientAliases(String type, Principal[] issuers) { return new String[]{ALIAS}; }
    public String[] getServerAliases(String type, Principal[] issuers) { return null; }
    public String chooseServerAlias(String type, Principal[] issuers, Socket socket) { return null; }
}
