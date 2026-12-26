import json, ssl, time, urllib.request, urllib.error, concurrent.futures, secrets

AUTH = 'https://8.163.29.60:10163'
CTX = ssl._create_unverified_context()
HDR = {'Content-Type': 'application/json', 'X-P2P-Client-Version': '0.3.0', 'X-P2P-Client-Protocol': '2'}

def req(method, path, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    headers = dict(HDR)
    if token:
        headers['Authorization'] = 'Bearer ' + token
    r = urllib.request.Request(AUTH + path, data=data, method=method, headers=headers)
    t0 = time.perf_counter()
    try:
        with urllib.request.urlopen(r, context=CTX, timeout=20) as resp:
            text = resp.read().decode()
            return resp.status, (json.loads(text) if text else None), (time.perf_counter() - t0) * 1000
    except urllib.error.HTTPError as e:
        text = e.read().decode()
        try:
            j = json.loads(text)
        except Exception:
            j = None
        return e.code, j, (time.perf_counter() - t0) * 1000

suffix = secrets.token_hex(4)
username = 'r2_' + suffix
password = 'r2test123456'
st, j, ms = req('POST', '/api/register', {'username': username, 'password': password})
print('register', st, j.get('ok') if j else None, f'{ms:.1f}ms')
st, j, ms = req('POST', '/api/login', {'username': username, 'password': password})
print('login', st, j.get('ok') if j else None, f'{ms:.1f}ms')
token = j['token']
st1, hd, _ = req('POST', '/api/device', {}, token)
st2, cd, _ = req('POST', '/api/device', {}, token)
print('devices', st1, st2, 'host=' + str(hd.get('device_id')), 'ctrl=' + str(cd.get('device_id')))

base_lat = []
for _ in range(5):
    _, _, ms = req('GET', '/api/meta')
    base_lat.append(round(ms, 1))
print('meta-baseline-ms', json.dumps(base_lat))

during = []
probing = True
def probe():
    while probing:
        try:
            _, _, ms = req('GET', '/api/meta')
            during.append(round(ms, 1))
        except Exception as ex:
            during.append(-1)
        time.sleep(0.04)

with concurrent.futures.ThreadPoolExecutor(max_workers=1) as pe:
    fut = pe.submit(probe)
    t0 = time.perf_counter()
    with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
        wrongs = list(ex.map(lambda _: req('POST', '/api/login', {'username': username, 'password': 'wrong-password-xx'}), range(10)))
    conc_ms = (time.perf_counter() - t0) * 1000
    probing = False
    fut.result()

wrong_status = [w[0] for w in wrongs]
max_single = max(w[2] for w in wrongs)
print('concurrent-wrong-logins', json.dumps(wrong_status), f'total={conc_ms:.1f}ms', f'maxSingle={max_single:.1f}ms')
print('meta-during-ms', json.dumps(during), 'max=' + str(max(during) if during else -1))

st, j, ms = req('POST', '/api/login', {'username': username, 'password': password})
login2_ok = st == 200 and j and j.get('ok') is True
token2 = j.get('token') if j else None
print('post-concurrency-login', st, bool(j and j.get('ok')), f'{ms:.1f}ms')
st3, devlist, _ = req('GET', '/api/device', None, token2)
count = len(devlist.get('devices', [])) if devlist else -1
print('post-concurrency-devices', st3, 'count=' + str(count))

result = {
    'username': username, 'password': password, 'token': token2 or token,
    'host': {'id': hd['device_id'], 'secret': hd['device_secret']},
    'controller': {'id': cd['device_id'], 'secret': cd['device_secret']},
    'metaBaselineMs': base_lat,
    'metaDuringMs': during,
    'metaDuringMaxMs': max(during) if during else -1,
    'wrongLoginStatuses': wrong_status,
    'concurrentTotalMs': round(conc_ms, 1),
    'postLoginOk': login2_ok,
    'deviceCount': count,
}
with open('/tmp/r2-account.json', 'w') as f:
    json.dump(result, f, indent=2)
ok = all(s == 401 for s in wrong_status) and result['metaDuringMaxMs'] < 1000 and login2_ok and count == 2
print('AUTH_R2_RESULT', 'PASS' if ok else 'FAIL', 'metaDuringMaxMs=' + str(result['metaDuringMaxMs']))
raise SystemExit(0 if ok else 1)
