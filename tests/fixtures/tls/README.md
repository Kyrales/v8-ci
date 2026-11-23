Local HTTPS test fixture only. Self-signed localhost certificate and disposable PKCS#8 key; never use for a real service. Generated for TLS verification regression tests. No production credentials.

The `chain-*` fixtures model a leaf with an IP SAN for 127.0.0.1, signed by a lower CA, then an upper CA and a root CA. The server presents only the leaf and lower CA. The unrelated PEM is the self-signed localhost fixture in PEM format. Only the disposable leaf key is included for the chain.
