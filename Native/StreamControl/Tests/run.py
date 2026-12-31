"""Local Sunshine-compatibility test, run after scripts/build-desktop.sh.
Requires Python 3 with cryptography, openssl, and free loopback ports 47984 and 47989.
"""
import hashlib
import hmac
import http.server
import os
from pathlib import Path
import ssl
import subprocess
import tempfile
import threading
from urllib.parse import parse_qs, urlsplit

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

HERE = Path(__file__).resolve().parent
BUILD = Path(os.environ.get('MITV_DESKTOP_BUILD', HERE.parents[2] / '.build/desktop-mac'))
os.environ.setdefault('DEVELOPER_DIR', '/Library/Developer/CommandLineTools')


class TestHost:
    # Isolated, single-client fixture for Sunshine v2026.914.233613 src/nvhttp.cpp.
    # Only generated test certificates, the test PIN, and loopback are used.
    approved = False
    denied_once = False

    def pair(self, args, secure):
        ok = '<paired>1</paired>'
        if secure:
            assert self.approved and args['phrase'] == ['pairchallenge']
            return ok
        if args.get('phrase') == ['getservercert']:
            if not self.denied_once:
                self.denied_once = True
                return '<paired>0</paired>'
            self.client = bytes.fromhex(args['clientcert'][0])
            salt = bytes.fromhex(args['salt'][0])
            secret = hashlib.sha256(salt + b'0123').digest()[:16]
            self.cipher = Cipher(algorithms.AES(secret), modes.ECB())
            return ok + f'<plaincert>{cert.read_bytes().hex()}</plaincert>'
        if 'clientchallenge' in args:
            challenge = self.cipher.decryptor().update(bytes.fromhex(args['clientchallenge'][0]))
            self.secret, self.challenge = os.urandom(16), os.urandom(16)
            signature = x509.load_pem_x509_certificate(cert.read_bytes()).signature
            response = hashlib.sha256(challenge + signature + self.secret).digest() + self.challenge
            encrypted = self.cipher.encryptor().update(response)
            return ok + f'<challengeresponse>{encrypted.hex()}</challengeresponse>'
        if 'serverchallengeresp' in args:
            self.response = self.cipher.decryptor().update(bytes.fromhex(args['serverchallengeresp'][0]))
            private = serialization.load_pem_private_key(key.read_bytes(), password=None)
            signed = self.secret + private.sign(self.secret, padding.PKCS1v15(), hashes.SHA256())
            return ok + f'<pairingsecret>{signed.hex()}</pairingsecret>'
        signed = bytes.fromhex(args['clientpairingsecret'][0])
        client = x509.load_pem_x509_certificate(self.client)
        client.public_key().verify(signed[16:], signed[:16], padding.PKCS1v15(), hashes.SHA256())
        expected = hashlib.sha256(self.challenge + client.signature + signed[:16]).digest()
        assert hmac.compare_digest(self.response, expected)
        tls.load_verify_locations(cadata=self.client.decode())
        self.approved = True
        return ok


class Handler(http.server.BaseHTTPRequestHandler):
    host = TestHost()
    phase = 0

    def log_message(self, *args):
        pass

    def handle(self):
        try:
            super().handle()
        except (BrokenPipeError, ConnectionResetError):
            # The final test deliberately rejects the host key before sending HTTP.
            if Handler.phase != 6:
                raise

    def do_GET(self):
        request = urlsplit(self.path)
        args = parse_qs(request.query)
        secure = isinstance(self.connection, ssl.SSLSocket)
        if request.path == '/serverinfo':
            if secure:
                assert self.connection.getpeercert()
                Handler.phase += 1
            active = {3: 42, 4: 77}.get(Handler.phase, 0)
            result = ('<appversion>7.1.431.-1</appversion><GfeVersion>3.23.0.74</GfeVersion>'
                      '<HttpsPort>47984</HttpsPort><ServerCodecModeSupport>257</ServerCodecModeSupport>'
                      f'<currentgame>{active}</currentgame><PairStatus>{int(secure)}</PairStatus>'
                      f'<state>SUNSHINE_SERVER_{"BUSY" if active else "FREE"}</state>')
        elif request.path == '/pair':
            result = self.host.pair(args, secure)
        elif request.path == '/unpair':
            assert not secure and not self.host.approved
            result = '<paired>0</paired>'
        elif request.path == '/applist':
            assert secure
            result = ('<App><ID>77</ID><AppTitle>Different app</AppTitle></App>'
                      '<App><AppTitle>Desktop</AppTitle><ID>42</ID></App>')
        else:
            assert secure and request.path in ('/launch', '/resume')
            assert args['appid'] == ['42'] and args['corever'] == ['1'] and len(args['rikey'][0]) == 32
            assert Handler.phase != 4
            tag = 'resume' if Handler.phase == 3 else 'gamesession'
            assert (tag == 'resume') == (request.path == '/resume')
            session = {5: 'rtspenc://10.0.0.1:48010', 6: 'rtsp://127.0.0.1:48010'}.get(
                Handler.phase, 'rtspenc://127.0.0.1:48010')
            result = f'<{tag}>1</{tag}><sessionUrl0>{session}</sessionUrl0>'
        payload = f'<?xml version="1.0"?><root status_code="200">{result}</root>'.encode()
        self.send_response(200)
        self.send_header('Content-Length', str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


with tempfile.TemporaryDirectory() as root:
    tmp = Path(root)
    test, cert, key = tmp / 'run', tmp / 'server.pem', tmp / 'key.pem'
    subprocess.run(['clang', '-std=c11', '-Wall', '-Wextra', '-Werror', '-fsanitize=address,undefined',
                    '-I' + str(BUILD / 'common/src'), '-I' + str(BUILD / 'prefix/include'),
                    HERE / 'ControlTest.c', BUILD / 'prefix/lib/libdesktop.a', '-lexpat',
                    '-framework', 'CoreFoundation', '-framework', 'SystemConfiguration',
                    '-framework', 'CoreServices', '-o', test], check=True)
    subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                    '-subj', '/CN=TestSunshine', '-keyout', key, '-out', cert],
                   check=True, stderr=subprocess.DEVNULL)
    with http.server.HTTPServer(('127.0.0.1', 47989), Handler) as plain, \
         http.server.HTTPServer(('127.0.0.1', 47984), Handler) as https:
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(cert, key)
        tls.verify_mode = ssl.CERT_REQUIRED
        https.socket = tls.wrap_socket(https.socket, server_side=True)
        for server in (plain, https):
            threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            subprocess.run([test, tmp / 'client'], check=True, timeout=20)
            assert Handler.phase == 6 and Handler.host.approved
        finally:
            plain.shutdown()
            https.shutdown()
