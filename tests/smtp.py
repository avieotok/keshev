import socket,base64,email,email.policy
s=socket.socket(); s.setsockopt(socket.SOL_SOCKET,socket.SO_REUSEADDR,1); s.bind(('127.0.0.1',2525)); s.listen(); c,_=s.accept(); f=c.makefile('rwb')
def w(x): f.write(x.encode()+b'\r\n'); f.flush()
w('220 t')
while True:
    l=f.readline().decode().strip(); u=l.upper()
    if u.startswith('EHLO'): f.write(b'250-t\r\n250 AUTH PLAIN\r\n'); f.flush()
    elif u.startswith('AUTH'):
        a=l.split()
        if len(a)<3: w('334 '); a.append(f.readline().decode().strip())
        print('auth',base64.b64decode(a[2])); w('235 ok')
    elif u=='DATA':
        w('354 go'); d=b''
        while True:
            x=f.readline()
            if x==b'.\r\n': break
            d+=x[1:] if x.startswith(b'..') else x
        w('250 ok'); m=email.message_from_bytes(d,policy=email.policy.default); print('subject:',m['subject'])
        for p in m.walk(): print(p.get_content_type(),p.get_filename(),len(p.get_payload(decode=True) or b''))
        print(m.get_body().get_content()[:400],flush=True)
    elif u=='QUIT': w('221 bye'); break
    else: w('250 ok')
