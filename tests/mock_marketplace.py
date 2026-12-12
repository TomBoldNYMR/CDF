# Pretend Facebook Marketplace used by the automated tests (GitHub's Windows test machine runs the real
# app and Edge against it before every release). Lazy-loading results, slow-ish pages, real-sized photos,
# a login page, and switches (files in the state folder) to act out a block page or a layout change.
import http.server, socketserver, time, random, re, sys, urllib.parse, hashlib, os, tempfile
STATE = os.environ.get('MOCKFB_STATE', os.path.join(tempfile.gettempdir(), 'mockfb-state'))
os.makedirs(STATE, exist_ok=True)
def flag(name): return os.path.exists(os.path.join(STATE, name))
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8900
IMG = b"\xff\xd8" + bytes(180_000)            # ~180 KB "photo"
MAKES = [("Ford","Focus"),("Vauxhall","Corsa"),("Volkswagen","Golf"),("Toyota","Yaris"),("BMW","1 Series"),("Audi","A3"),("Nissan","Qashqai"),("Peugeot","208")]
def car(i):
    r = random.Random(i); mk, md = r.choice(MAKES); y = r.randint(2008, 2021)
    return dict(id=str(10**14 + i), title=f"{y} {mk} {md}", price=r.randint(8,80)*100, miles=r.randint(20,140), town=r.choice(["Leeds","York","Hull","Bristol"]))
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def send(self, body, ctype="text/html; charset=utf-8", delay=0.0):
        time.sleep(delay); self.send_response(200); self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def do_GET(self):
        u = urllib.parse.urlparse(self.path); q = urllib.parse.parse_qs(u.query)
        if u.path.startswith("/img/"): return self.send(IMG, "image/jpeg", 0.25)
        if u.path == "/login.html":
            return self.send(b"""<!doctype html><html><head><title>Log in</title></head><body><h1>facebook (mock)</h1>
<button id="go" onclick="document.cookie='c_user=1000123; max-age=31536000; path=/'; document.cookie='xs=abc; max-age=31536000; path=/';
document.cookie='datr=xyz; max-age=31536000; path=/'; location.href='/marketplace.html'">Log in</button></body></html>""")
        m = re.match(r"/marketplace/item/(\d+)/?", u.path)
        if m:
            i = int(m.group(1)) - 10**14; c = car(i); r = random.Random(i)
            if flag('sold') and i % 5 == 0:
                return self.send(b"<html><body><div role='main'><h2>This listing isn't available anymore</h2></div></body></html>", delay=0.3)
            if flag('pricedrop') and i % 3 == 0: c['price'] = int(c['price'] * 0.85) // 50 * 50
            imgs = "".join(f'<img src="/img/{i}-{k}.jpg" width="200">' for k in range(5))
            weeks = r.randint(0, 8)
            body = f"""<html><body><div role="main">{imgs}<h1>{c['title']}</h1><div>£{c['price']:,}</div>
<div>Listed {weeks} weeks ago in {c['town']}, United Kingdom</div><div>About this vehicle</div><div>Driven {c['miles']},000 miles</div>
<div>Manual transmission</div><div>Fuel type: Petrol</div><div>Seller's description</div><div>{r.choice(['Full service history, long MOT.','Clutch slipping, quick sale.','Head gasket gone, spares or repair.','Drives lovely, one owner.'])}</div>
<div>Location is approximate</div></div></body></html>"""
            return self.send(body.encode(), delay=0.5)
        if flag('blocked') and "/marketplace" in u.path:
            return self.send(b"<html><body><div role='main'><h2>You're Temporarily Blocked</h2><p>It looks like you were misusing this feature by going too fast.</p></div></body></html>", delay=0.2)
        if "/marketplace" in u.path and ("vehicles" in u.path or "search" in u.path):
            seed = int(hashlib.md5((u.path + str(q.get("query", [""])[0]) + str(q.get("sortBy", [""])[0])).encode()).hexdigest()[:6], 16)
            base = (seed % 50) * 1000
            rnd_no = int(open(os.path.join(STATE, 'round')).read() or 0) if flag('round') else 0
            # each later "round" (a later check) has 12 brand-new listings at the top, like a newest-first feed
            cards = [car(base + 500 + rnd_no * 100 + k) for k in range(12 * (rnd_no > 0))] + [car(base + n) for n in range(120)]
            js = ("const NOPRICE=" + ("true" if flag('noprice') else "false") + ";") + "const CARDS=" + str([[c['id'], c['title'], c['price'], c['miles'], c['town']] for c in cards]) + ";"
            body = f"""<html><body><div role="main" id="feed"></div><script>{js}
let n=0; function add(k){{ for(let j=0;j<k && n<CARDS.length;j++,n++){{ const c=CARDS[n]; const a=document.createElement('a');
a.href='/marketplace/item/'+c[0]+'/'; a.style.display='block'; a.style.height='300px';
a.innerHTML='<img src="/img/'+c[0]+'.jpg" width="200"><div>'+(NOPRICE?'':'£'+c[2].toLocaleString('en-GB'))+'</div><div>'+c[1]+'</div><div>'+c[4]+', United Kingdom</div><div>'+c[3]+'K miles</div>';
document.getElementById('feed').appendChild(a); }} }}
setTimeout(()=>add(24), 700); let busy=false;
window.addEventListener('scroll', ()=>{{ if(busy) return; busy=true; setTimeout(()=>{{ add(24); busy=false; }}, 900); }});
</script></body></html>"""
            return self.send(body.encode(), delay=0.4)
        return self.send(b"<html><body><div role='main'>Marketplace</div></body></html>", delay=0.3)
class S(socketserver.ThreadingMixIn, http.server.HTTPServer): daemon_threads = True
S(("127.0.0.1", PORT), H).serve_forever()
