#ifndef C_MOONLIGHT_BRIDGE_H
#define C_MOONLIGHT_BRIDGE_H

#include <stdint.h>
#include <stddef.h>
#include <stdbool.h>
#include "Limelight.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    uint8_t* cert_pem;
    size_t cert_pem_len;
    uint8_t* key_pem;
    size_t key_pem_len;
    uint8_t* p12_der;
    size_t p12_der_len;
} ss_client_identity_t;

int ss_generate_client_identity(const char* p12_password, ss_client_identity_t* out_id);
void ss_free_client_identity(ss_client_identity_t* id);

int ss_build_p12(const uint8_t* cert_pem, size_t cert_pem_len,
                 const uint8_t* key_pem, size_t key_pem_len,
                 const char* p12_password,
                 uint8_t** out_p12, size_t* out_p12_len);

int ss_extract_cert_signature(const uint8_t* cert_pem, size_t cert_pem_len,
                              uint8_t** out_sig, size_t* out_sig_len);

int ss_hash(bool use_sha256, const uint8_t* data, size_t data_len,
            uint8_t* out_digest, size_t* out_digest_len);

int ss_aes128_ecb_encrypt(const uint8_t* key16, const uint8_t* in_data, size_t len, uint8_t* out_data);
int ss_aes128_ecb_decrypt(const uint8_t* key16, const uint8_t* in_data, size_t len, uint8_t* out_data);

int ss_sign_data(const uint8_t* key_pem, size_t key_pem_len, bool use_sha256,
                 const uint8_t* data, size_t data_len,
                 uint8_t** out_sig, size_t* out_sig_len);

int ss_verify_signature(const uint8_t* cert_pem, size_t cert_pem_len, bool use_sha256,
                        const uint8_t* data, size_t data_len,
                        const uint8_t* sig, size_t sig_len);

// Fill buffer with cryptographically secure random bytes.
int ss_random_bytes(uint8_t* out, size_t len);
void ss_free(void* ptr);

// Import a PKCS#12 bundle into an isolated temporary macOS keychain (avoids login.keychain collision & prompts).
// Caller receives retained SecIdentityRef + SecKeychainRef and must call ss_cleanup_temp_keychain when done.
int ss_import_p12_ephemeral(const uint8_t* p12_der, size_t p12_len,
                            const char* p12_password,
                            const char* temp_kc_path,
                            void** out_identity_ref,
                            void** out_keychain_ref);
void ss_cleanup_temp_keychain(void* keychain_ref, const char* temp_kc_path);

#ifdef __cplusplus
}
#endif

#endif // C_MOONLIGHT_BRIDGE_H
