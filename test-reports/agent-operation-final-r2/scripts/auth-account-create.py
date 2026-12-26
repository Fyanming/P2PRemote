import json, ssl, urllib.request, urllib.error, secrets

AUTH = 'https://8.163.29.60:10163'
CTX = ssl._create_unverified_context()
HDR = {'Content-Type': 'application/json', 'X-P2P-Client-Version': '0.3.0', 'X-P2P-Client-Protocol': '2'}

def req(method, path, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    headers = dict(HDR)
    if token:
        headers['Authorization'] = 'Bearer ' + token
    r = urllib.request.Request(AUTH + path, data=data, method=method, headers=headers)
    try:
        with urllib.request.urlopen(r, context=CTX, timeout=20) as resp:
            t = resp.read().decode()
            return resp.status, (json.loads(t) if t else None)
    except urllib.error.HTTPError as e:
        t = e.read().decode()
        try:
            j = json.loads(t)
        except Exception:
            j = None
        return e.code, j

username = 'fin2_' + secrets.token_hex(4)
password = 'fintest123456'
st, j = req('POST', '/api/register', {'username': username, 'password': password})
print('register', st, j.get('ok') if j else None)
st, j = req('POST', '/api/login', {'username': username, 'password': password})
token = j['token']
st1, hd = req('POST', '/api/device', {}, token)
st2, cd = req('POST', '/api/device', {}, token)
print('devices', st1, hd.get('device_id'), st2, cd.get('device_id'))
out = {
    'username': username, 'password': password, 'token': token,
    'host': {'id': hd['device_id'], 'secret': hd['device_secret']},
    'controller': {'id': cd['device_id'], 'secret': cd['device_secret']},
}
with open('/tmp/final-account.json', 'w') as f:
    json.dump(out, f, indent=2)
print('saved')
