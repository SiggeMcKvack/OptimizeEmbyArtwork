"""Dev only: complete Emby wizard and create Movies/TV libraries with default fetchers."""
import json, time, urllib.request as u
B = "http://localhost:8096/emby"
def req(m, path, body=None, token=None):
    h = {"Content-Type": "application/json",
         "X-Emby-Authorization": 'Emby Client="dev", Device="cli", DeviceId="dev1", Version="1"'}
    if token: h["X-Emby-Token"] = token
    r = u.Request(B + path, method=m, data=json.dumps(body).encode() if body is not None else None, headers=h)
    d = u.urlopen(r).read()
    return json.loads(d) if d else None
for _ in range(60):
    try: req("GET", "/System/Info/Public"); break
    except Exception: time.sleep(1)
req("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
req("POST", "/Startup/User", {"Name": "admin", "Password": ""})
req("POST", "/Startup/Complete")
tok = req("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": ""})["AccessToken"]
for name, ct, path in [("Movies", "movies", "/media/movies"), ("TV", "tvshows", "/media/tv")]:
    av = req("GET", f"/Libraries/AvailableOptions?LibraryContentType={ct}", token=tok)
    o = av["DefaultLibraryOptions"]
    o["TypeOptions"] = [{"Type": t["Type"],
        "MetadataFetchers": [f["Name"] for f in t["MetadataFetchers"] if f["DefaultEnabled"]],
        "MetadataFetcherOrder": [f["Name"] for f in t["MetadataFetchers"]],
        "ImageFetchers": [f["Name"] for f in t["ImageFetchers"] if f["DefaultEnabled"]],
        "ImageFetcherOrder": [f["Name"] for f in t["ImageFetchers"]],
        "ImageOptions": t.get("DefaultImageOptions", [])} for t in av["TypeOptions"]]
    o["PathInfos"] = [{"Path": path}]
    o["DownloadImagesInAdvance"] = True  # store artwork locally at scan time
    req("POST", f"/Library/VirtualFolders?name={name}&collectionType={ct}&refreshLibrary=true", {"LibraryOptions": o}, tok)
print(tok)
