import csv, os, requests, sys
from datetime import datetime, timezone
from pathlib import Path

def rows(folder):
    folder.mkdir(parents=True, exist_ok=True)
    for year in range(2021, datetime.now(timezone.utc).year + 1):
        path = folder / f"{year}.csv"
        if not path.exists():
            response = requests.get(f"https://earthquake.usgs.gov/fdsnws/event/1/query?format=csv&starttime={year}-01-01&endtime={year+1}-01-01&minmagnitude=4.5", timeout=120)
            response.raise_for_status()
            path.write_bytes(response.content)
        with path.open() as source:
            for row in csv.DictReader(source):
                if row["type"] != "earthquake" or int(row["time"][:4]) != year:
                    continue
                x, y = float(row["longitude"]), float(row["latitude"])
                region = ("North " if y >= 0 else "South ") + ("Pacific" if abs(x) >= 120 else "America" if x < -30 else "Atlantic" if x < 30 else "Asia" if y >= 0 else "Indian")
                yield dict(id=row["id"], year=year, month=int(row["time"][5:7]), mag=float(row["mag"]), place=row["place"][:60], region=region, lon=x, lat=y)

if __name__ == "__main__":
    base = os.environ["RADAR_PROJECT_URL"].rstrip("/")
    session = requests.Session()
    session.headers["Authorization"] = "Bearer " + os.environ["RADAR_KEY"]
    def post(path, body):
        r = session.post(base + "/databases" + path, json=body, timeout=90)
        if not r.ok:
            raise RuntimeError(r.status_code, r.text[:400])
    data = list(rows(Path(sys.argv[1])))
    fields = [dict(name=k, type=t, searchable=k=="place", required=True) for k,t in zip(["year","month","mag","place","region","lon","lat"],["Whole","Whole","Real","Text","Text","Real","Real"])]
    regions = [r for r in os.environ.get("RADAR_REGIONS", "").split(",") if r]
    post("", {"name":"radar", **({"regions":regions} if regions else {})})
    post("/radar/collections", dict(name="events", mode="Schema", fields=fields))
    for i in range(0,len(data),500):
        post("/radar/collections/events/bulk/insert", dict(documents=data[i:i+500]))
    post("/radar/collections/events/indexes", dict(name="by_strength", fields=["mag"]))
    post("/radar/collections", dict(name="sums"))
    sums = []
    for year in sorted({d["year"] for d in data}):
        events = [d for d in data if d["year"] == year]
        for step in range(45, 91):
            monthly = {}
            for event in events:
                if event["mag"] < step / 10:
                    continue
                group = monthly.setdefault((event["region"],event["month"]),[0,0])
                group[0] += 1
                group[1] = max(group[1],event["mag"])
            sums.append(dict(id=f"y{year}m{step}",year=year,bins=[[k[0],k[1],*v] for k,v in monthly.items()]))
    post("/radar/collections/sums/bulk/insert",dict(documents=sums))
    print(len(data),len(sums))
