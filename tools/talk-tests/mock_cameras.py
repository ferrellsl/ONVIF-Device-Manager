"""Mock cameras for ODM's push-to-talk tests (see run.ps1).

  python mock_cameras.py onvif <port> <encoding> <payload-type> <rate>
      an RTSP server with Digest auth (user "test", password "secret") that offers an ONVIF
      backchannel, answers DESCRIBE/SETUP/PLAY/GET_PARAMETER/TEARDOWN, records the RTP it
      receives on the backchannel and checks it: RTP v2, the payload type, sequence and
      timestamp steps, and that the decoded audio is a 1 kHz tone.
  python mock_cameras.py camhi <port>
      a HiChip web server (Basic auth, same login) with call_invite.cgi, checking the frames.
Prints PASS/FAIL lines and exits 0 when everything passed.
"""
import audioop
import base64
import hashlib
import math
import socket
import struct
import sys

USER, PASSWORD, REALM, NONCE = 'test', 'secret', 'mock', 'n0nce'
failures = []


def check(ok, what):
    print(('  ok    ' if ok else '  FAIL  ') + what)
    if not ok:
        failures.append(what)


def read_request(conn, buf):
    while b'\r\n\r\n' not in buf:
        data = conn.recv(65536)
        if not data:
            return None, None, buf
        buf += data
    head, _, rest = buf.partition(b'\r\n\r\n')
    lines = head.decode('latin1').split('\r\n')
    headers = {}
    for line in lines[1:]:
        k, _, v = line.partition(':')
        headers[k.strip().lower()] = v.strip()
    return lines[0], headers, rest


def tone_frequency(pcm, rate):
    samples = struct.unpack('<%dh' % (len(pcm) // 2), pcm)
    crossings = sum(1 for a, b in zip(samples, samples[1:]) if a < 0 <= b)
    return crossings * rate / max(1, len(samples)), max(abs(s) for s in samples)


def digest_ok(header, method, uri):
    if not header.startswith('Digest '):
        return False
    fields = {}
    for part in header[7:].split(','):
        k, _, v = part.strip().partition('=')
        fields[k] = v.strip('"')
    md5 = lambda s: hashlib.md5(s.encode()).hexdigest()
    ha1 = md5('%s:%s:%s' % (USER, REALM, PASSWORD))
    ha2 = md5('%s:%s' % (method, fields.get('uri', '')))
    return fields.get('response') == md5('%s:%s:%s' % (ha1, NONCE, ha2)) and fields.get('uri') == uri


def onvif(port, encoding, pt, rate):
    srv = socket.socket()
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(('127.0.0.1', port))
    srv.listen(4)
    srv.settimeout(20)
    sdp = ('v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=mock\r\nt=0 0\r\n'
           'm=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\na=control:track1\r\na=recvonly\r\n'
           'm=audio 0 RTP/AVP 0\r\na=control:track2\r\na=recvonly\r\n'
           'm=audio 0 RTP/AVP %d\r\na=rtpmap:%d %s/%d\r\na=control:backchannel\r\na=sendonly\r\n') % (pt, pt, encoding, rate)
    talked = False
    while not talked:            # the probe connection, then the talk connection
        conn, _ = srv.accept()
        conn.settimeout(10)
        buf, rtp = b'', []
        try:
            while True:
                if not buf:
                    data = conn.recv(65536)
                    if not data:
                        break
                    buf = data
                if buf[:1] == b'$':
                    while len(buf) < 4:
                        buf += conn.recv(65536)
                    n = struct.unpack('>H', buf[2:4])[0]
                    while len(buf) < 4 + n:
                        buf += conn.recv(65536)
                    rtp.append((buf[1], buf[4:4 + n]))
                    buf = buf[4 + n:]
                    continue
                line, headers, buf = read_request(conn, buf)
                if line is None:
                    break
                method, uri, _ = line.split(' ')
                cseq = headers.get('cseq', '0')
                reply = lambda status, extra='', body='': conn.sendall(
                    ('RTSP/1.0 %s\r\nCSeq: %s\r\n%s%s\r\n' % (status, cseq, extra,
                     'Content-Length: %d\r\n' % len(body) if body else '')).encode() + body.encode())
                if not digest_ok(headers.get('authorization', ''), method, uri):
                    reply('401 Unauthorized', 'WWW-Authenticate: Digest realm="%s", nonce="%s"\r\n' % (REALM, NONCE))
                    continue
                if method == 'DESCRIBE':
                    check(headers.get('require') == 'www.onvif.org/ver20/backchannel', 'DESCRIBE carries Require: backchannel')
                    reply('200 OK', 'Content-Type: application/sdp\r\nContent-Base: rtsp://127.0.0.1:%d/stream/\r\n' % port, sdp)
                elif method == 'SETUP':
                    check(uri == 'rtsp://127.0.0.1:%d/stream/backchannel' % port, 'SETUP on the backchannel track (%s)' % uri)
                    check('interleaved=0-1' in headers.get('transport', ''), 'SETUP asks for RTP over the RTSP connection')
                    reply('200 OK', 'Session: 12345678;timeout=60\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n')
                elif method == 'PLAY':
                    check(headers.get('session') == '12345678', 'PLAY carries the session')
                    reply('200 OK', 'Session: 12345678\r\n')
                    conn.sendall(b'$\x01\x00\x08' + b'\x81\xc9\x00\x01' + b'\x00' * 4)   # an RTCP packet, to be drained
                elif method == 'TEARDOWN':
                    reply('200 OK', 'Session: 12345678\r\n')
                    talked = True
                    break
                else:
                    reply('200 OK')
        except socket.timeout:
            pass
        conn.close()
        if rtp:
            talked = True
    check(len(rtp) >= 40, '%d RTP packets received in about 1.5 s (50 a second)' % len(rtp))
    if not rtp:
        return
    channels = {c for c, _ in rtp}
    check(channels == {0}, 'all on interleaved channel 0')
    first = rtp[0][1]
    check(first[0] == 0x80 and first[1] & 0x7F == pt and first[1] & 0x80, 'RTP v2, payload type %d, marker on the first' % pt)
    seqs = [struct.unpack('>H', p[2:4])[0] for _, p in rtp]
    stamps = [struct.unpack('>I', p[4:8])[0] for _, p in rtp]
    step = rate // 50
    check(all((b - a) & 0xFFFF == 1 for a, b in zip(seqs, seqs[1:])), 'sequence numbers step by 1')
    check(all((b - a) & 0xFFFFFFFF == step for a, b in zip(stamps, stamps[1:])), 'timestamps step by %d (20 ms)' % step)
    payload = b''.join(p[12:] for _, p in rtp)
    if encoding == 'PCMU':
        pcm = audioop.ulaw2lin(payload, 2)
    elif encoding == 'PCMA':
        pcm = audioop.alaw2lin(payload, 2)
    else:
        pcm = audioop.byteswap(payload, 2)
    freq, peak = tone_frequency(pcm, rate)
    check(abs(freq - 1000) < 30 and 10000 < peak < 14000, 'decoded audio is the 1 kHz tone (%.0f Hz, peak %d)' % (freq, peak))


def camhi(port):
    srv = socket.socket()
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(('127.0.0.1', port))
    srv.listen(4)
    srv.settimeout(20)
    conn, _ = srv.accept()
    conn.settimeout(10)
    line, headers, buf = read_request(conn, b'')
    auth = 'Basic ' + base64.b64encode(('%s:%s' % (USER, PASSWORD)).encode()).decode()
    check(line.startswith('GET /call_invite.cgi?chn=1&type=g711a&'), 'call_invite.cgi requested')
    check(headers.get('authorization') == auth, 'Basic login sent')
    body = 'Session-ID: 1942332\r\nAEnc-Format: g711a 64000 0 1\r\nTransport-Type: TCP RTP\r\nAudio-Port: 0\r\n'
    conn.sendall(('HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: %d\r\n\r\n%s' % (len(body), body)).encode())
    line, headers, buf = read_request(conn, buf)
    check(line == 'POST http://127.0.0.1/call_invite.cgi?sessid=1942332 HTTP/1.1', 'session confirmed with POST (%s)' % line)
    frames = []
    try:
        while True:
            while len(buf) < 20:
                data = conn.recv(65536)
                if not data:
                    raise EOFError
                buf += data
            length = struct.unpack('>H', buf[2:4])[0]
            while len(buf) < 4 + length:
                buf += conn.recv(65536)
            frames.append(buf[:4 + length])
            buf = buf[4 + length:]
    except (EOFError, socket.timeout):
        pass
    check(len(frames) >= 50, '%d frames (200 ms of silence first, then about 1 s of tone)' % len(frames))
    check(all(struct.unpack('>H', f[2:4])[0] == 176 and len(f) == 180 for f in frames), 'every frame: length field 176, 180 bytes')
    stamps = [struct.unpack('>I', f[8:12])[0] for f in frames]
    check(all(b - a == 160 for a, b in zip(stamps, stamps[1:])), 'timestamps step by 160')
    check(all(b == 0xD5 for b in frames[0][20:]), 'first frames are A-law silence')
    pcm = audioop.alaw2lin(b''.join(f[20:] for f in frames[10:]), 2)
    freq, peak = tone_frequency(pcm, 8000)
    check(abs(freq - 1000) < 30 and 10000 < peak < 14000, 'decoded audio is the 1 kHz tone (%.0f Hz, peak %d)' % (freq, peak))


if __name__ == '__main__':
    if sys.argv[1] == 'onvif':
        onvif(int(sys.argv[2]), sys.argv[3], int(sys.argv[4]), int(sys.argv[5]))
    else:
        camhi(int(sys.argv[2]))
    print('PASSED' if not failures else '%d FAILED' % len(failures))
    sys.exit(1 if failures else 0)
