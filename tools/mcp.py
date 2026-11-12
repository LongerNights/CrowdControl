import sys, json, urllib.request
sys.stdout.reconfigure(encoding="utf-8")
def call(tool, args=None, raw=False):
    body = {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":tool,"arguments":args or {}}}
    req = urllib.request.Request("http://localhost:7357/mcp", data=json.dumps(body).encode(), headers={"Content-Type":"application/json","Accept":"application/json, text/event-stream"})
    r = urllib.request.urlopen(req, timeout=300).read().decode()
    if r.startswith("event:") or r.startswith("data:"):
        r = "\n".join(l[5:] for l in r.splitlines() if l.startswith("data:"))
    j = json.loads(r)
    if raw: return j
    res = j.get("result", j)
    out = []
    for c in res.get("content", []):
        if c.get("type") == "text": out.append(c["text"])
    return "\n".join(out) if out else json.dumps(res)
if __name__ == "__main__":
    if sys.argv[1] == "--list":
        req = urllib.request.Request("http://localhost:7357/mcp", data=json.dumps({"jsonrpc":"2.0","id":1,"method":"tools/list"}).encode(), headers={"Content-Type":"application/json","Accept":"application/json"})
        j = json.loads(urllib.request.urlopen(req).read().decode())
        for t in j["result"]["tools"]:
            print(t["name"], "::", t["description"][:160].replace("\n"," "))
    else:
        a = {} if len(sys.argv) < 3 or sys.argv[2].startswith("@") else json.loads(sys.argv[2])
        if len(sys.argv) > 2 and sys.argv[2].startswith("@"):
            a = json.load(open(sys.argv[2][1:]))
        print(call(sys.argv[1], a))
