import csv, os, sys
from urllib.request import urlopen
from terrascale import TerraScaleClient
from datetime import datetime, timezone
from pathlib import Path

def rows(folder):
    folder.mkdir(parents=True, exist_ok=True)
    for year in range(2021, datetime.now(timezone.utc).year + 1):
        path = folder / f"{year}.csv"
        if not path.exists():
            with urlopen(f"https://earthquake.usgs.gov/fdsnws/event/1/query?format=csv&starttime={year}-01-01&endtime={year+1}-01-01&minmagnitude=4.5", timeout=120) as response:
                path.write_bytes(response.read())
        with path.open() as source:
            for row in csv.DictReader(source):
                if row["type"] != "earthquake" or int(row["time"][:4]) != year:
                    continue
                x, y = float(row["longitude"]), float(row["latitude"])
                region = ("North " if y >= 0 else "South ") + ("Pacific" if abs(x) >= 120 else "America" if x < -30 else "Atlantic" if x < 30 else "Asia" if y >= 0 else "Indian")
                yield dict(id=row["id"], time=int(datetime.fromisoformat(row["time"].replace("Z","+00:00")).timestamp()*1000), year=year, month=int(row["time"][5:7]), mag=float(row["mag"]), place=row["place"][:60], region=region, lon=x, lat=y)

def seed(client: TerraScaleClient, folder: Path):
    data=list(rows(folder))
    fields = [dict(name=k, type=t, searchable=k=="place", required=True) for k,t in zip(["time","year","month","mag","place","region","lon","lat"],["Whole","Whole","Whole","Real","Text","Text","Real","Real"])]
    regions = [r for r in os.environ.get("RADAR_REGIONS", "").split(",") if r]
    client.create_database("radar", regions=regions)
    db = client.db("radar")
    events = db.collection("events")
    events.create(mode="schema", fields=fields)
    for i in range(0, len(data), 250):
        events.bulk_insert(data[i:i+250])
    events.create_index("by_strength", ["mag"])
    summaries = db.collection("sums")
    summaries.create()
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
    for i in range(0,len(sums),250):
        summaries.bulk_insert(sums[i:i+250])
    for collection in ("radar_status","radar_limits","radar_vectors","radar_watches"):
        db.collection(collection).create()
    print(len(data),len(sums))

if __name__ == "__main__":
    root, separator, project = os.environ["RADAR_PROJECT_URL"].rstrip("/").rpartition("/projects/")
    if not separator or not project:
        raise ValueError("RADAR_PROJECT_URL must end in /projects/<id>")
    with TerraScaleClient(root, project_id=project, api_key=os.environ["RADAR_KEY"], timeout=90) as client:
        seed(client, Path(sys.argv[1]))
