package org.avatarstar.android;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;

import org.json.JSONObject;

import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.Map;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/** The optional login record is encrypted with an app-scoped Android Keystore key. */
final class RememberedLogin {
    private static final String ENTRY = "credentials";
    private final SharedPreferences preferences;
    private final String keyAlias;

    RememberedLogin(Context context, String namespace) {
        preferences = context.getSharedPreferences(namespace, Context.MODE_PRIVATE);
        keyAlias = context.getPackageName() + "." + namespace;
    }

    Map<String, String> load() {
        String record = preferences.getString(ENTRY, null);
        if (record == null) return Map.of();
        try {
            String[] fields = record.split(":", -1);
            if (fields.length != 2) throw new IllegalArgumentException("Invalid saved record");
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, key(false), new GCMParameterSpec(128, decode(fields[0])));
            byte[] clear = cipher.doFinal(decode(fields[1]));
            var saved = new JSONObject(new String(clear, StandardCharsets.UTF_8));
            return Map.of("account", saved.getString("account"), "password", saved.getString("password"));
        } catch (Exception error) {
            Log.w(ScriptUi.TAG, "Cannot restore the remembered login: " + error.getClass().getSimpleName());
            return Map.of();
        }
    }

    void save(String account, String password) {
        try {
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, key(true));
            var saved = new JSONObject().put("account", account).put("password", password);
            byte[] ciphertext = cipher.doFinal(saved.toString().getBytes(StandardCharsets.UTF_8));
            preferences.edit().putString(ENTRY, encode(cipher.getIV()) + ":" + encode(ciphertext)).apply();
        } catch (Exception error) {
            Log.w(ScriptUi.TAG, "Cannot remember the login: " + error.getClass().getSimpleName());
        }
    }

    void clear() { preferences.edit().remove(ENTRY).apply(); }

    private SecretKey key(boolean create) throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.getKey(keyAlias, null) instanceof SecretKey key) return key;
        if (!create) throw new IllegalStateException("Missing remembered login key");
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(keyAlias, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setKeySize(256).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
        return generator.generateKey();
    }

    private static byte[] decode(String field) { return Base64.decode(field, Base64.NO_WRAP); }
    private static String encode(byte[] field) { return Base64.encodeToString(field, Base64.NO_WRAP); }
}
