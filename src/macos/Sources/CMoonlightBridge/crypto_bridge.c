#include "CMoonlightBridge.h"

#include <stdlib.h>
#include <string.h>

#include <openssl/evp.h>
#include <openssl/rsa.h>
#include <openssl/pem.h>
#include <openssl/x509.h>
#include <openssl/x509v3.h>
#include <openssl/pkcs12.h>
#include <openssl/rand.h>
#include <openssl/bio.h>
#include <openssl/bn.h>
#include <openssl/err.h>

static int copy_bio_mem(BIO* bio, uint8_t** out_buf, size_t* out_len) {
    BUF_MEM* bptr = NULL;
    BIO_get_mem_ptr(bio, &bptr);
    if (!bptr || bptr->length == 0) return -1;
    uint8_t* buf = (uint8_t*)malloc(bptr->length + 1);
    if (!buf) return -1;
    memcpy(buf, bptr->data, bptr->length);
    buf[bptr->length] = '\0';
    *out_buf = buf;
    *out_len = bptr->length;
    return 0;
}

static EVP_PKEY* load_private_key_pem(const uint8_t* pem, size_t len) {
    BIO* bio = BIO_new_mem_buf(pem, (int)len);
    if (!bio) return NULL;
    EVP_PKEY* pkey = PEM_read_bio_PrivateKey(bio, NULL, NULL, NULL);
    BIO_free(bio);
    return pkey;
}

static X509* load_cert_pem(const uint8_t* pem, size_t len) {
    BIO* bio = BIO_new_mem_buf(pem, (int)len);
    if (!bio) return NULL;
    X509* cert = PEM_read_bio_X509(bio, NULL, NULL, NULL);
    BIO_free(bio);
    return cert;
}

int ss_generate_client_identity(const char* p12_password, ss_client_identity_t* out_id) {
    if (!out_id) return -1;
    memset(out_id, 0, sizeof(*out_id));

    int rc = -1;
    EVP_PKEY* pkey = NULL;
    X509* x509 = NULL;
    X509_NAME* name = NULL;
    BIO* cert_bio = NULL;
    BIO* key_bio = NULL;
    PKCS12* p12 = NULL;
    BIO* p12_bio = NULL;

    pkey = EVP_RSA_gen(2048);
    if (!pkey) goto cleanup;

    x509 = X509_new();
    if (!x509) goto cleanup;

    if (!X509_set_version(x509, 2)) goto cleanup;
    if (!ASN1_INTEGER_set(X509_get_serialNumber(x509), 1)) goto cleanup;
    X509_gmtime_adj(X509_get_notBefore(x509), -86400);
    X509_gmtime_adj(X509_get_notAfter(x509), 60L * 60L * 24L * 365L * 20L);
    if (!X509_set_pubkey(x509, pkey)) goto cleanup;

    name = X509_get_subject_name(x509);
    if (!name) goto cleanup;
    if (!X509_NAME_add_entry_by_txt(name, "CN", MBSTRING_ASC,
                                    (const unsigned char*)"NVIDIA GameStream Client", -1, -1, 0))
        goto cleanup;
    if (!X509_set_issuer_name(x509, name)) goto cleanup;

    if (X509_sign(x509, pkey, EVP_sha256()) == 0) goto cleanup;

    cert_bio = BIO_new(BIO_s_mem());
    key_bio = BIO_new(BIO_s_mem());
    if (!cert_bio || !key_bio) goto cleanup;

    if (!PEM_write_bio_X509(cert_bio, x509)) goto cleanup;
    if (!PEM_write_bio_PrivateKey(key_bio, pkey, NULL, NULL, 0, NULL, NULL)) goto cleanup;

    if (copy_bio_mem(cert_bio, &out_id->cert_pem, &out_id->cert_pem_len) != 0) goto cleanup;
    if (copy_bio_mem(key_bio, &out_id->key_pem, &out_id->key_pem_len) != 0) goto cleanup;

    // Explicit legacy 3DES + SHA-1 MAC for macOS 13 SecPKCS12Import compatibility (OpenSSL 3.x defaults to SHA-256 MAC).
    p12 = PKCS12_create(p12_password ? p12_password : "", "SideSpan", pkey, x509, NULL,
                        NID_pbe_WithSHA1And3_Key_TripleDES_CBC,
                        NID_pbe_WithSHA1And3_Key_TripleDES_CBC,
                        2048, -1, 0);
    if (!p12) goto cleanup;
    if (!PKCS12_set_mac(p12, p12_password ? p12_password : "", -1, NULL, 0, 2048, EVP_sha1()))
        goto cleanup;

    p12_bio = BIO_new(BIO_s_mem());
    if (!p12_bio) goto cleanup;
    if (!i2d_PKCS12_bio(p12_bio, p12)) goto cleanup;
    if (copy_bio_mem(p12_bio, &out_id->p12_der, &out_id->p12_der_len) != 0) goto cleanup;

    rc = 0;

cleanup:
    if (rc != 0) ss_free_client_identity(out_id);
    BIO_free(p12_bio);
    PKCS12_free(p12);
    BIO_free(key_bio);
    BIO_free(cert_bio);
    X509_free(x509);
    EVP_PKEY_free(pkey);
    return rc;
}

void ss_free_client_identity(ss_client_identity_t* id) {
    if (!id) return;
    if (id->cert_pem) free(id->cert_pem);
    if (id->key_pem) {
        OPENSSL_cleanse(id->key_pem, id->key_pem_len);
        free(id->key_pem);
    }
    if (id->p12_der) {
        OPENSSL_cleanse(id->p12_der, id->p12_der_len);
        free(id->p12_der);
    }
    memset(id, 0, sizeof(*id));
}

int ss_build_p12(const uint8_t* cert_pem, size_t cert_pem_len,
                 const uint8_t* key_pem, size_t key_pem_len,
                 const char* p12_password,
                 uint8_t** out_p12, size_t* out_p12_len) {
    int rc = -1;
    X509* x509 = load_cert_pem(cert_pem, cert_pem_len);
    EVP_PKEY* pkey = load_private_key_pem(key_pem, key_pem_len);
    PKCS12* p12 = NULL;
    BIO* bio = NULL;
    if (!x509 || !pkey) goto cleanup;

    p12 = PKCS12_create(p12_password ? p12_password : "", "SideSpan", pkey, x509, NULL,
                        NID_pbe_WithSHA1And3_Key_TripleDES_CBC,
                        NID_pbe_WithSHA1And3_Key_TripleDES_CBC,
                        2048, -1, 0);
    if (!p12) goto cleanup;
    if (!PKCS12_set_mac(p12, p12_password ? p12_password : "", -1, NULL, 0, 2048, EVP_sha1()))
        goto cleanup;

    bio = BIO_new(BIO_s_mem());
    if (!bio || !i2d_PKCS12_bio(bio, p12)) goto cleanup;
    rc = copy_bio_mem(bio, out_p12, out_p12_len);

cleanup:
    BIO_free(bio);
    PKCS12_free(p12);
    EVP_PKEY_free(pkey);
    X509_free(x509);
    return rc;
}

int ss_extract_cert_signature(const uint8_t* cert_pem, size_t cert_pem_len,
                              uint8_t** out_sig, size_t* out_sig_len) {
    X509* cert = load_cert_pem(cert_pem, cert_pem_len);
    if (!cert) return -1;

    const ASN1_BIT_STRING* sig = NULL;
    X509_get0_signature(&sig, NULL, cert);
    if (!sig || !sig->data || sig->length <= 0) {
        X509_free(cert);
        return -1;
    }

    uint8_t* buf = (uint8_t*)malloc((size_t)sig->length);
    if (!buf) {
        X509_free(cert);
        return -1;
    }
    memcpy(buf, sig->data, (size_t)sig->length);
    *out_sig = buf;
    *out_sig_len = (size_t)sig->length;
    X509_free(cert);
    return 0;
}

int ss_hash(bool use_sha256, const uint8_t* data, size_t data_len,
            uint8_t* out_digest, size_t* out_digest_len) {
    const EVP_MD* md = use_sha256 ? EVP_sha256() : EVP_sha1();
    unsigned int dlen = 0;
    if (!EVP_Digest(data, data_len, out_digest, &dlen, md, NULL))
        return -1;
    *out_digest_len = (size_t)dlen;
    return 0;
}

int ss_aes128_ecb_encrypt(const uint8_t* key16, const uint8_t* in_data, size_t len, uint8_t* out_data) {
    if ((len % 16) != 0) return -1;
    EVP_CIPHER_CTX* ctx = EVP_CIPHER_CTX_new();
    if (!ctx) return -1;
    int rc = -1;
    int out1 = 0, out2 = 0;
    if (!EVP_EncryptInit_ex(ctx, EVP_aes_128_ecb(), NULL, key16, NULL)) goto cleanup;
    if (!EVP_CIPHER_CTX_set_padding(ctx, 0)) goto cleanup;
    if (!EVP_EncryptUpdate(ctx, out_data, &out1, in_data, (int)len)) goto cleanup;
    if (!EVP_EncryptFinal_ex(ctx, out_data + out1, &out2)) goto cleanup;
    rc = 0;
cleanup:
    EVP_CIPHER_CTX_free(ctx);
    return rc;
}

int ss_aes128_ecb_decrypt(const uint8_t* key16, const uint8_t* in_data, size_t len, uint8_t* out_data) {
    if ((len % 16) != 0) return -1;
    EVP_CIPHER_CTX* ctx = EVP_CIPHER_CTX_new();
    if (!ctx) return -1;
    int rc = -1;
    int out1 = 0, out2 = 0;
    if (!EVP_DecryptInit_ex(ctx, EVP_aes_128_ecb(), NULL, key16, NULL)) goto cleanup;
    if (!EVP_CIPHER_CTX_set_padding(ctx, 0)) goto cleanup;
    if (!EVP_DecryptUpdate(ctx, out_data, &out1, in_data, (int)len)) goto cleanup;
    if (!EVP_DecryptFinal_ex(ctx, out_data + out1, &out2)) goto cleanup;
    rc = 0;
cleanup:
    EVP_CIPHER_CTX_free(ctx);
    return rc;
}

int ss_sign_data(const uint8_t* key_pem, size_t key_pem_len, bool use_sha256,
                 const uint8_t* data, size_t data_len,
                 uint8_t** out_sig, size_t* out_sig_len) {
    EVP_PKEY* pkey = load_private_key_pem(key_pem, key_pem_len);
    if (!pkey) return -1;
    EVP_MD_CTX* ctx = EVP_MD_CTX_new();
    if (!ctx) { EVP_PKEY_free(pkey); return -1; }

    int rc = -1;
    const EVP_MD* md = use_sha256 ? EVP_sha256() : EVP_sha1();
    size_t sig_len = 0;
    uint8_t* sig = NULL;

    if (!EVP_DigestSignInit(ctx, NULL, md, NULL, pkey)) goto cleanup;
    if (!EVP_DigestSignUpdate(ctx, data, data_len)) goto cleanup;
    if (!EVP_DigestSignFinal(ctx, NULL, &sig_len)) goto cleanup;
    sig = (uint8_t*)malloc(sig_len);
    if (!sig) goto cleanup;
    if (!EVP_DigestSignFinal(ctx, sig, &sig_len)) { free(sig); goto cleanup; }

    *out_sig = sig;
    *out_sig_len = sig_len;
    rc = 0;

cleanup:
    EVP_MD_CTX_free(ctx);
    EVP_PKEY_free(pkey);
    return rc;
}

int ss_verify_signature(const uint8_t* cert_pem, size_t cert_pem_len, bool use_sha256,
                        const uint8_t* data, size_t data_len,
                        const uint8_t* sig, size_t sig_len) {
    X509* cert = load_cert_pem(cert_pem, cert_pem_len);
    if (!cert) return -1;
    EVP_PKEY* pkey = X509_get_pubkey(cert);
    X509_free(cert);
    if (!pkey) return -1;

    EVP_MD_CTX* ctx = EVP_MD_CTX_new();
    if (!ctx) { EVP_PKEY_free(pkey); return -1; }

    const EVP_MD* md = use_sha256 ? EVP_sha256() : EVP_sha1();
    int rc = -1;
    if (EVP_DigestVerifyInit(ctx, NULL, md, NULL, pkey) &&
        EVP_DigestVerifyUpdate(ctx, data, data_len)) {
        int vr = EVP_DigestVerifyFinal(ctx, sig, sig_len);
        rc = (vr == 1) ? 1 : 0;
    }

    EVP_MD_CTX_free(ctx);
    EVP_PKEY_free(pkey);
    return rc;
}

int ss_random_bytes(uint8_t* out, size_t len) {
    return RAND_bytes(out, (int)len) == 1 ? 0 : -1;
}

void ss_free(void* ptr) {
    if (ptr) free(ptr);
}

#include <Security/Security.h>
#include <unistd.h>

#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"

int ss_import_p12_ephemeral(const uint8_t* p12_der, size_t p12_len,
                            const char* p12_password,
                            const char* temp_kc_path,
                            void** out_identity_ref,
                            void** out_keychain_ref) {
    if (!p12_der || p12_len == 0 || !temp_kc_path || !out_identity_ref || !out_keychain_ref)
        return -1;
    *out_identity_ref = NULL;
    *out_keychain_ref = NULL;

    unlink(temp_kc_path);
    SecKeychainRef kc = NULL;
    const char* kc_pass = p12_password ? p12_password : "ss-ephemeral";
    OSStatus cr = SecKeychainCreate(temp_kc_path, (UInt32)strlen(kc_pass), kc_pass, false, NULL, &kc);
    if (cr != errSecSuccess || !kc) return (int)cr;

    CFDataRef p12_data = CFDataCreate(kCFAllocatorDefault, p12_der, (CFIndex)p12_len);
    CFStringRef pass_str = CFStringCreateWithCString(kCFAllocatorDefault, kc_pass, kCFStringEncodingUTF8);
    const void* keys[2] = { kSecImportExportPassphrase, kSecImportExportKeychain };
    const void* vals[2] = { pass_str, kc };
    CFDictionaryRef opts = CFDictionaryCreate(kCFAllocatorDefault, keys, vals, 2,
                                              &kCFTypeDictionaryKeyCallBacks,
                                              &kCFTypeDictionaryValueCallBacks);
    CFArrayRef items = NULL;
    OSStatus st = SecPKCS12Import(p12_data, opts, &items);
    CFRelease(opts);
    CFRelease(pass_str);
    CFRelease(p12_data);

    if (st != errSecSuccess || !items || CFArrayGetCount(items) == 0) {
        if (items) CFRelease(items);
        SecKeychainDelete(kc);
        CFRelease(kc);
        unlink(temp_kc_path);
        return st != errSecSuccess ? (int)st : -2;
    }

    CFDictionaryRef first = (CFDictionaryRef)CFArrayGetValueAtIndex(items, 0);
    CFTypeRef id_ref = first ? CFDictionaryGetValue(first, kSecImportItemIdentity) : NULL;
    if (!id_ref) {
        CFRelease(items);
        SecKeychainDelete(kc);
        CFRelease(kc);
        unlink(temp_kc_path);
        return -3;
    }

    CFRetain(id_ref);
    CFRelease(items);
    *out_identity_ref = (void*)id_ref;
    *out_keychain_ref = (void*)kc;
    return 0;
}

void ss_cleanup_temp_keychain(void* keychain_ref, const char* temp_kc_path) {
    if (keychain_ref) {
        SecKeychainRef kc = (SecKeychainRef)keychain_ref;
        SecKeychainDelete(kc);
        CFRelease(kc);
    }
    if (temp_kc_path) {
        unlink(temp_kc_path);
    }
}

#pragma clang diagnostic pop
