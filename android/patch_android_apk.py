"""GGX RU Patch for Android — APK / XAPK / APKS Patcher & V1+V2 Signer.

Usage:
  python patch_android_apk.py <input.apk | input.xapk | input.apks> [output.apk]

What it does:
  1. Injects Frida Gadget arm64 (libggxru.so) into lib/arm64-v8a/libmain.so DT_NEEDED via LIEF.
  2. Bundles offline Russian localization payload inside lib/arm64-v8a/:
       - libggxru.so         (Frida Gadget arm64)
       - libggxru.config.so  (offline script config, zero network ports)
       - libggxru-agent.so   (compiled frida-il2cpp-bridge TypeScript agent)
       - libggxru-pack.so    (gzipped ru_pack.json: 93,990 story + 65K master + UI)
       - libggxru-font.so    (Ubuntu-Bold.ttf proportional Cyrillic font)
       - libggxru-sprites.so (ZIP of 94 localized Russian UI sprites + dc_signatures.json)
  3. 4KB-aligns uncompressed .so files and 4-byte-aligns other uncompressed entries (Android 11+ compliant).
  4. Signs the APK with BOTH JAR Signature (v1) AND APK Signature Scheme v2 using a persistent
     project signing key (keys/ggxru_signing.pem + .crt) so future updates install cleanly over old builds!
  5. Supports single .apk AND split archives (.xapk / .apks), patching the split that owns libmain.so
     and re-signing every APK inside the split bundle with the same key.
"""
import argparse
import base64
import datetime
import hashlib
import io
import json
import os
import struct
import sys
import zipfile
from pathlib import Path

import lief
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding, rsa
from cryptography.hazmat.primitives.serialization import pkcs7
from cryptography.x509.oid import NameOID

sys.stdout.reconfigure(encoding="utf-8")

HERE = Path(__file__).resolve().parent
PAYLOAD_DIR = HERE / "payload"
KEYS_DIR = HERE / "keys"
LIB_PREFIX = "lib/arm64-v8a/"


def ensure_signing_key() -> tuple[rsa.RSAPrivateKey, x509.Certificate]:
    KEYS_DIR.mkdir(parents=True, exist_ok=True)
    key_path = KEYS_DIR / "ggxru_signing.pem"
    crt_path = KEYS_DIR / "ggxru_signing.crt"

    if key_path.exists() and crt_path.exists():
        priv = serialization.load_pem_private_key(key_path.read_bytes(), password=None)
        cert = x509.load_pem_x509_certificate(crt_path.read_bytes())
        return priv, cert

    print("Generating persistent Android APK signing key (RSA-2048, 30 years)...")
    priv = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    subject = issuer = x509.Name([
        x509.NameAttribute(NameOID.COMMON_NAME, "GGX RU Patch"),
        x509.NameAttribute(NameOID.ORGANIZATION_NAME, "GGX RU Community"),
    ])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (
        x509.CertificateBuilder()
        .subject_name(subject)
        .issuer_name(issuer)
        .public_key(priv.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - datetime.timedelta(days=1))
        .not_valid_after(now + datetime.timedelta(days=365 * 30))
        .sign(priv, hashes.SHA256())
    )
    key_path.write_bytes(
        priv.private_bytes(
            serialization.Encoding.PEM,
            serialization.PrivateFormat.PKCS8,
            serialization.NoEncryption(),
        )
    )
    crt_path.write_bytes(cert.public_bytes(serialization.Encoding.PEM))
    print(f"Saved signing key to {KEYS_DIR} (keep this folder safe for seamless updates!)")
    return priv, cert


def _lp32(data: bytes) -> bytes:
    return struct.pack("<I", len(data)) + data


def _build_v1_signature(entries: list[tuple[str, bytes]], priv: rsa.RSAPrivateKey, cert: x509.Certificate) -> list[tuple[str, bytes]]:
    """Build standard JAR v1 META-INF/MANIFEST.MF, GGXRU.SF, GGXRU.RSA."""
    mf_lines = ["Manifest-Version: 1.0", "Created-By: GGX RU Patcher", ""]
    sf_sections = []
    for name, data in entries:
        digest = base64.b64encode(hashlib.sha256(data).digest()).decode("ascii")
        section = f"Name: {name}\r\nSHA-256-Digest: {digest}\r\n\r\n"
        mf_lines.append(f"Name: {name}")
        mf_lines.append(f"SHA-256-Digest: {digest}")
        mf_lines.append("")
        sf_sec_digest = base64.b64encode(hashlib.sha256(section.encode("utf-8")).digest()).decode("ascii")
        sf_sections.append(f"Name: {name}\r\nSHA-256-Digest: {sf_sec_digest}\r\n\r\n")

    mf_bytes = ("\r\n".join(mf_lines) + "\r\n").encode("utf-8")
    mf_digest = base64.b64encode(hashlib.sha256(mf_bytes).digest()).decode("ascii")
    sf_header = (
        "Signature-Version: 1.0\r\n"
        "Created-By: GGX RU Patcher\r\n"
        f"SHA-256-Digest-Manifest: {mf_digest}\r\n"
        "X-Android-APK-Signed: 2\r\n\r\n"
    )
    sf_bytes = (sf_header + "".join(sf_sections)).encode("utf-8")

    # PKCS#7 detached signature (DER)
    rsa_der = (
        pkcs7.PKCS7SignatureBuilder()
        .set_data(sf_bytes)
        .add_signer(cert, priv, hashes.SHA256())
        .sign(serialization.Encoding.DER, [pkcs7.PKCS7Options.DetachedSignature, pkcs7.PKCS7Options.Binary])
    )
    return [
        ("META-INF/MANIFEST.MF", mf_bytes),
        ("META-INF/GGXRU.SF", sf_bytes),
        ("META-INF/GGXRU.RSA", rsa_der),
    ]


def _write_aligned_zip(entries: list[tuple[zipfile.ZipInfo, bytes]]) -> bytes:
    """Write a ZIP archive with proper 4096-byte alignment for stored .so files & 4-byte for other stored files."""
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zout:
        for zi, data in entries:
            out_zi = zipfile.ZipInfo(zi.filename, zi.date_time)
            out_zi.compress_type = zi.compress_type
            out_zi.external_attr = zi.external_attr
            out_zi.flag_bits = zi.flag_bits & ~0x08  # clear data descriptor flag

            if out_zi.compress_type == zipfile.ZIP_STORED:
                align = 4096 if zi.filename.endswith(".so") else 4
                # Local file header size = 30 + len(filename_bytes) + len(extra)
                fname_len = len(out_zi.filename.encode("utf-8"))
                cur_pos = buf.tell()
                header_end = cur_pos + 30 + fname_len
                rem = header_end % align
                if rem != 0:
                    pad = align - rem
                    out_zi.extra = b"\x00" * pad
            zout.writestr(out_zi, data)
    return buf.getvalue()


def _find_eocd(apk: bytes) -> int:
    """Locate End of Central Directory (EOCD) record offset."""
    max_back = min(len(apk), 65535 + 22)
    start = len(apk) - max_back
    idx = apk.rfind(b"PK\x05\x06", start)
    if idx < 0:
        raise ValueError("Invalid ZIP/APK: EOCD not found")
    return idx


def _chunk_digests_sha256(section: bytes) -> list[bytes]:
    CHUNK = 1024 * 1024
    digests = []
    mv = memoryview(section)
    pos = 0
    total = len(section)
    while pos < total:
        end = min(pos + CHUNK, total)
        chunk = mv[pos:end]
        h = hashlib.sha256()
        h.update(b"\xa5")
        h.update(struct.pack("<I", len(chunk)))
        h.update(chunk)
        digests.append(h.digest())
        pos = end
    return digests


def sign_apk_v2(zip_bytes: bytes, priv: rsa.RSAPrivateKey, cert: x509.Certificate) -> bytes:
    """Insert Android APK Signature Scheme v2 Signing Block into an aligned APK."""
    eocd_off = _find_eocd(zip_bytes)
    cd_size, cd_off = struct.unpack_from("<II", zip_bytes, eocd_off + 12)

    sec1 = zip_bytes[:cd_off]
    sec2 = zip_bytes[cd_off:eocd_off]
    eocd = bytearray(zip_bytes[eocd_off:])
    # Per APK Sig Scheme v2 spec, EOCD cd_offset field is set to start of APK Signing Block (== original cd_off)
    struct.pack_into("<I", eocd, 16, cd_off)

    # 1. Compute top-level SHA-256 content digest across all 3 sections
    all_chunks = _chunk_digests_sha256(sec1) + _chunk_digests_sha256(sec2) + _chunk_digests_sha256(bytes(eocd))
    top_h = hashlib.sha256()
    top_h.update(b"\x5a")
    top_h.update(struct.pack("<I", len(all_chunks)))
    for d in all_chunks:
        top_h.update(d)
    content_digest = top_h.digest()

    # Algorithm ID 0x0103 = RSASSA-PKCS1-v1_5 with SHA-256
    ALG_ID = 0x0103
    digest_entry = struct.pack("<I", ALG_ID) + _lp32(content_digest)
    digests_seq = _lp32(digest_entry)

    cert_der = cert.public_bytes(serialization.Encoding.DER)
    certs_seq = _lp32(cert_der)
    attrs_seq = b""

    signed_data = _lp32(digests_seq) + _lp32(certs_seq) + _lp32(attrs_seq)

    sig_bytes = priv.sign(signed_data, padding.PKCS1v15(), hashes.SHA256())
    sig_entry = struct.pack("<I", ALG_ID) + _lp32(sig_bytes)
    signatures_seq = _lp32(sig_entry)

    pub_der = priv.public_key().public_bytes(
        serialization.Encoding.DER,
        serialization.PublicFormat.SubjectPublicKeyInfo,
    )

    signer = _lp32(signed_data) + _lp32(signatures_seq) + _lp32(pub_der)
    signers = _lp32(signer)
    v2_scheme_val = _lp32(signers)

    # Pair: uint64(len(id + val)) + uint32(0x7109871a) + val
    V2_BLOCK_ID = 0x7109871A
    pair_body = struct.pack("<I", V2_BLOCK_ID) + v2_scheme_val
    pairs = struct.pack("<Q", len(pair_body)) + pair_body

    # Pad signing block to 4096-byte multiple (recommended for verity / alignment)
    # Total APK Signing Block size = 8 + len(pairs) + 8 + 16
    raw_total = 8 + len(pairs) + 8 + 16
    rem = raw_total % 4096
    if rem != 0:
        pad_needed = 4096 - rem
        if pad_needed < 12:
            pad_needed += 4096
        VERITY_PADDING_ID = 0x42726577
        pad_val = b"\x00" * (pad_needed - 12)
        pad_body = struct.pack("<I", VERITY_PADDING_ID) + pad_val
        pairs += struct.pack("<Q", len(pad_body)) + pad_body

    # size_of_block (excluding first 8 bytes) = len(pairs) + 8 + 16
    size_of_block = len(pairs) + 8 + 16
    signing_block = (
        struct.pack("<Q", size_of_block)
        + pairs
        + struct.pack("<Q", size_of_block)
        + b"APK Sig Block 42"
    )

    new_cd_off = cd_off + len(signing_block)
    new_eocd = bytearray(zip_bytes[eocd_off:])
    struct.pack_into("<I", new_eocd, 16, new_cd_off)

    return sec1 + signing_block + sec2 + bytes(new_eocd)


def is_v1_sig_file(filename: str) -> bool:
    if not filename.startswith("META-INF/"):
        return False
    leaf = filename.split("/")[-1].upper()
    return leaf == "MANIFEST.MF" or leaf.endswith((".SF", ".RSA", ".EC", ".DSA"))


def patch_single_apk(apk_bytes: bytes, priv: rsa.RSAPrivateKey, cert: x509.Certificate, inject_payload: bool) -> bytes:
    zin = zipfile.ZipFile(io.BytesIO(apk_bytes), "r")
    names = zin.namelist()
    has_libmain = (LIB_PREFIX + "libmain.so") in names

    if inject_payload and not has_libmain:
        raise ValueError(f"APK does not contain {LIB_PREFIX}libmain.so (arm64-v8a required)")
    if (LIB_PREFIX + "libggxru.so") in names:
        print("  [NOTE] APK already contains libggxru.so — refreshing payload & agent!")

    new_libmain = None
    if has_libmain and inject_payload:
        libmain = lief.ELF.parse(io.BytesIO(zin.read(LIB_PREFIX + "libmain.so")))
        if "libggxru.so" not in list(libmain.libraries):
            libmain.add_library("libggxru.so")
        builder = lief.ELF.Builder(libmain)
        builder.build()
        new_libmain = bytes(builder.get_build())
        print(f"  Patched libmain.so DT_NEEDED -> {list(lief.ELF.parse(io.BytesIO(new_libmain)).libraries)}")

    kept_entries: list[tuple[zipfile.ZipInfo, bytes]] = []
    manifest_inputs: list[tuple[str, bytes]] = []
    skip_existing = {
        LIB_PREFIX + "libggxru.so",
        LIB_PREFIX + "libggxru.config.so",
        LIB_PREFIX + "libggxru-agent.so",
        LIB_PREFIX + "libggxru-pack.so",
        LIB_PREFIX + "libggxru-font.so",
        LIB_PREFIX + "libggxru-sprites.so",
        LIB_PREFIX + "libggxru-build.so",
    }

    for info in zin.infolist():
        if is_v1_sig_file(info.filename):
            continue
        if inject_payload and info.filename in skip_existing:
            continue
        if info.filename == LIB_PREFIX + "libmain.so" and new_libmain is not None:
            data = new_libmain
        else:
            data = zin.read(info.filename)
        kept_entries.append((info, data))
        if not info.is_dir():
            manifest_inputs.append((info.filename, data))

    if inject_payload:
        ref = zin.getinfo(LIB_PREFIX + "libmain.so")
        config_bytes = json.dumps({
            "interaction": {
                "type": "script",
                "path": "./libggxru-agent.so",
                "on_change": "ignore",
            },
            "runtime": "v8",
            "teardown": "minimal",
        }).encode("utf-8")

        required_payloads = {
            "libggxru.so": PAYLOAD_DIR / "libggxru.so",
            "libggxru-agent.so": PAYLOAD_DIR / "libggxru-agent.so",
            "libggxru-pack.so": PAYLOAD_DIR / "libggxru-pack.so",
            "libggxru-font.so": PAYLOAD_DIR / "libggxru-font.so",
            "libggxru-sprites.so": PAYLOAD_DIR / "libggxru-sprites.so",
        }
        for name, path in required_payloads.items():
            if not path.exists():
                raise FileNotFoundError(f"Missing payload file: {path}")

        extra_blobs = [
            (LIB_PREFIX + "libggxru.so", required_payloads["libggxru.so"].read_bytes()),
            (LIB_PREFIX + "libggxru.config.so", config_bytes),
            (LIB_PREFIX + "libggxru-agent.so", required_payloads["libggxru-agent.so"].read_bytes()),
            (LIB_PREFIX + "libggxru-pack.so", required_payloads["libggxru-pack.so"].read_bytes()),
            (LIB_PREFIX + "libggxru-font.so", required_payloads["libggxru-font.so"].read_bytes()),
            (LIB_PREFIX + "libggxru-sprites.so", required_payloads["libggxru-sprites.so"].read_bytes()),
        ]
        # Game build this APK is made from, so the in-game updater can tell when a newer game build is out
        game_build = os.environ.get("GGX_GAME_BUILD", "").strip()
        if game_build:
            extra_blobs.append((LIB_PREFIX + "libggxru-build.so", game_build.encode("ascii")))
        for fname, data in extra_blobs:
            zi = zipfile.ZipInfo(fname, ref.date_time)
            # Match libmain.so compression (stored uncompressed when extractNativeLibs=false, or deflate when true)
            zi.compress_type = ref.compress_type
            zi.external_attr = ref.external_attr
            kept_entries.append((zi, data))
            manifest_inputs.append((fname, data))
            print(f"  + {fname} ({len(data) / (1024*1024):.2f} MB)")

    # Add JAR v1 signature entries
    sig_entries = _build_v1_signature(manifest_inputs, priv, cert)
    now_dt = datetime.datetime.now().timetuple()[:6]
    for sname, sdata in sig_entries:
        zi = zipfile.ZipInfo(sname, now_dt)
        zi.compress_type = zipfile.ZIP_DEFLATED
        kept_entries.append((zi, sdata))

    aligned_zip = _write_aligned_zip(kept_entries)
    signed_apk = sign_apk_v2(aligned_zip, priv, cert)
    return signed_apk


def patch_file(src_path: Path, dst_path: Path | None):
    priv, cert = ensure_signing_key()
    ext = src_path.suffix.lower()

    if ext == ".apk":
        out = dst_path or src_path.with_name(src_path.stem + "_RU_signed.apk")
        print(f"Patching APK: {src_path}")
        patched = patch_single_apk(src_path.read_bytes(), priv, cert, inject_payload=True)
        out.write_bytes(patched)
        print(f"\n[OK] Patched & signed (V1+V2) APK saved to:\n  {out} ({len(patched)/(1024*1024):.2f} MB)")
        return out

    if ext in (".xapk", ".apks"):
        out = dst_path or src_path.with_name(src_path.stem + "_RU_signed" + ext)
        print(f"Patching split bundle ({ext}): {src_path}")
        with zipfile.ZipFile(src_path, "r") as zin, zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as zout:
            patched_any = False
            for info in zin.infolist():
                data = zin.read(info.filename)
                if info.filename.lower().endswith(".apk"):
                    sub = zipfile.ZipFile(io.BytesIO(data), "r")
                    has_main = (LIB_PREFIX + "libmain.so") in sub.namelist()
                    print(f"  Processing inner APK: {info.filename} (has libmain.so = {has_main})")
                    data = patch_single_apk(data, priv, cert, inject_payload=has_main)
                    if has_main:
                        patched_any = True
                zi = zipfile.ZipInfo(info.filename, info.date_time)
                zi.compress_type = info.compress_type
                zout.writestr(zi, data)
            if not patched_any:
                raise ValueError("No inner APK inside bundle contained lib/arm64-v8a/libmain.so!")
        print(f"\n[OK] Patched & signed split bundle saved to:\n  {out} ({out.stat().st_size/(1024*1024):.2f} MB)")
        return out

    raise ValueError(f"Unsupported input format '{ext}'. Expected .apk, .xapk, or .apks")


def main():
    ap = argparse.ArgumentParser(description="Patch Muv-Luv Girls Garden X Android APK/XAPK with full Russian localization")
    ap.add_argument("input", help="Path to original .apk, .xapk, or .apks")
    ap.add_argument("output", nargs="?", default=None, help="Optional output path")
    args = ap.parse_args()
    patch_file(Path(args.input), Path(args.output) if args.output else None)


if __name__ == "__main__":
    main()
