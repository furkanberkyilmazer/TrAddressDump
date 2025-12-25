using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OsmSharp;
using OsmSharp.Streams;
using NetTopologySuite.Geometries;
using OsmSharp.Tags;

internal class Program
{
    private const string TurkeyPbfUrl = "https://download.geofabrik.de/europe/turkey-latest.osm.pbf";

    static async Task Main()
    {
        Console.OutputEncoding = Encoding.UTF8;

        var workDir = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(workDir);

        var pbfPath = Path.Combine(workDir, "turkey-latest.osm.pbf");

        Console.WriteLine("1) PBF indiriliyor (Türkiye - OSM / Geofabrik) ...");
        await DownloadAsync(TurkeyPbfUrl, pbfPath);

        var outDir = Path.Combine(workDir, "tr_hierarchy_by_city");
        Directory.CreateDirectory(outDir);


        Console.WriteLine("2) Pass-1: Relation + street/places meta toplanıyor ...");

        var adminRelations = new List<AdminRelationRaw>(capacity: 250_000);
        var boundaryWayIds = new HashSet<long>(); 

        var placeNodeIds = new HashSet<long>();
        var streetWayIds = new HashSet<long>();
        var streetMeta = new Dictionary<long, (string Name, string Highway)>();

        using (var fs = File.OpenRead(pbfPath))
        {
            var src = new PBFOsmStreamSource(fs);
            long seen = 0;
            var lastLog = DateTime.UtcNow;

            foreach (var osm in src)
            {
                seen++;
                if ((DateTime.UtcNow - lastLog).TotalSeconds >= 10)
                {
                    Console.WriteLine($"   pass1: {seen:n0} | adminRel:{adminRelations.Count:n0} boundaryWays:{boundaryWayIds.Count:n0} streetWays:{streetWayIds.Count:n0} places:{placeNodeIds.Count:n0}");
                    lastLog = DateTime.UtcNow;
                }

                if (osm?.Tags is null || osm.Tags.Count == 0) continue;

              
                if (osm is Relation rel)
                {
                    if (!TryGet(rel.Tags, "boundary", out var boundary) || boundary != "administrative") continue;
                    if (!TryGet(rel.Tags, "admin_level", out var lvl) || (lvl != "4" && lvl != "6" && lvl != "8")) continue;
                    if (!TryGet(rel.Tags, "name", out var name) || string.IsNullOrWhiteSpace(name)) continue;

                    if (IsExplicitNonTurkey(rel.Tags)) continue;

                    if (lvl == "4" && name.EndsWith(" İli", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var nameTr = TryGet(rel.Tags, "name:tr", out var ntr) ? ntr : null;

                    var members = rel.Members ?? Array.Empty<RelationMember>();
                    var outerWays = members
                        .Where(m => m.Type == OsmGeoType.Way && (m.Role == "outer" || m.Role == "" || m.Role == "boundary"))
                        .Select(m => m.Id)
                        .Where(id => id != 0)
                        .Distinct()
                        .ToArray();

                    if (outerWays.Length == 0) continue;

                    foreach (var wid in outerWays) boundaryWayIds.Add(wid);

                    adminRelations.Add(new AdminRelationRaw(
                        RelId: rel.Id ?? 0,
                        AdminLevel: lvl,
                        Name: name,
                        NameTr: nameTr,
                        OuterWayIds: outerWays
                    ));
                    continue;
                }

                if (osm is Node node)
                {
                    if (TryGet(node.Tags, "place", out var place) &&
                        (place == "suburb" || place == "quarter" || place == "neighbourhood") &&
                        TryGet(node.Tags, "name", out var pname) && !string.IsNullOrWhiteSpace(pname))
                    {
                        if (IsExplicitNonTurkey(node.Tags)) continue;
                        var nid = node.Id ?? 0;
                        if (nid != 0) placeNodeIds.Add(nid);
                    }
                    continue;
                }

                
                if (osm is Way way)
                {
                    if (TryGet(way.Tags, "highway", out var highway) &&
                        TryGet(way.Tags, "name", out var wname) && !string.IsNullOrWhiteSpace(wname))
                    {
                        if (IsExplicitNonTurkey(way.Tags)) continue;

                        var wid = way.Id ?? 0;
                        if (wid == 0) continue;

                        streetWayIds.Add(wid);
                        streetMeta[wid] = (wname, highway);
                    }
                }
            }
        }

        Console.WriteLine($"   Pass1 tamam: adminRel={adminRelations.Count:n0}, boundaryWayIds={boundaryWayIds.Count:n0}, streetWayIds={streetWayIds.Count:n0}, places={placeNodeIds.Count:n0}");

        
        Console.WriteLine("3) Pass-2: Gerekli way node listeleri okunuyor (boundary + streets) ...");

        var neededWayIds = new HashSet<long>(boundaryWayIds);
        foreach (var wid in streetWayIds) neededWayIds.Add(wid);

        var wayNodes = new Dictionary<long, long[]>(capacity: neededWayIds.Count);

        using (var fs = File.OpenRead(pbfPath))
        {
            var src = new PBFOsmStreamSource(fs);
            long seen = 0;
            var lastLog = DateTime.UtcNow;

            foreach (var osm in src)
            {
                seen++;
                if ((DateTime.UtcNow - lastLog).TotalSeconds >= 10)
                {
                    Console.WriteLine($"   pass2: {seen:n0} | wayNodes:{wayNodes.Count:n0}/{neededWayIds.Count:n0}");
                    lastLog = DateTime.UtcNow;
                }

                if (osm is Way w)
                {
                    var wid = w.Id ?? 0;
                    if (wid == 0 || !neededWayIds.Contains(wid)) continue;

                    if (w.Nodes != null && w.Nodes.Length > 1)
                        wayNodes[wid] = w.Nodes;

                    if (wayNodes.Count == neededWayIds.Count) break;
                }
            }
        }

       
        Console.WriteLine("4) Pass-3: Gerekli node koordinatları toplanıyor ...");

        var neededNodeIds = new HashSet<long>(placeNodeIds);
        foreach (var arr in wayNodes.Values)
            foreach (var nid in arr)
                neededNodeIds.Add(nid);

        var nodeCoords = new Dictionary<long, Coordinate>(capacity: neededNodeIds.Count);

        using (var fs = File.OpenRead(pbfPath))
        {
            var src = new PBFOsmStreamSource(fs);
            long seen = 0;
            var lastLog = DateTime.UtcNow;

            foreach (var osm in src)
            {
                seen++;
                if ((DateTime.UtcNow - lastLog).TotalSeconds >= 10)
                {
                    Console.WriteLine($"   pass3: {seen:n0} | coords:{nodeCoords.Count:n0}/{neededNodeIds.Count:n0}");
                    lastLog = DateTime.UtcNow;
                }

                if (osm is Node n)
                {
                    var id = n.Id ?? 0;
                    if (id == 0 || !neededNodeIds.Contains(id)) continue;
                    if (n.Latitude == null || n.Longitude == null) continue;

                    nodeCoords[id] = new Coordinate(n.Longitude.Value, n.Latitude.Value);

                    if (nodeCoords.Count == neededNodeIds.Count) break;
                }
            }
        }

       
        Console.WriteLine("5) Admin poligonları oluşturuluyor (stitch) ...");

        var gf = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);

        var adminPolys = new List<AdminPoly>(capacity: adminRelations.Count);

        int ok = 0, fail = 0;

        foreach (var ar in adminRelations)
        {
            var segments = new List<List<Coordinate>>();

            foreach (var wid in ar.OuterWayIds)
            {
                if (!wayNodes.TryGetValue(wid, out var nids)) continue;

                var coords = new List<Coordinate>(nids.Length);
                foreach (var nid in nids)
                    if (nodeCoords.TryGetValue(nid, out var c))
                        coords.Add(c);

                if (coords.Count < 2) continue;

                coords = coords
                    .Where((c, i) => i == 0 || !c.Equals2D(coords[i - 1]))
                    .ToList();

                if (coords.Count < 2) continue;

                segments.Add(coords);
            }

            if (segments.Count == 0) { fail++; continue; }

            var rings = StitchToRings(segments);

            if (rings.Count == 0) { fail++; continue; }

            Polygon? best = null;
            double bestArea = 0;

            foreach (var ringCoords in rings)
            {
                if (ringCoords.Count < 4) continue;

                if (!ringCoords[0].Equals2D(ringCoords[^1]))
                    ringCoords.Add(ringCoords[0]);

                try
                {
                    var lr = gf.CreateLinearRing(ringCoords.ToArray());
                    if (!lr.IsValid) continue;

                    var poly = gf.CreatePolygon(lr);
                    if (!poly.IsValid) continue;

                    var area = Math.Abs(poly.Area);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        best = poly;
                    }
                }
                catch { }
            }

            if (best == null) { fail++; continue; }

            var nm = ChooseTr(ar.NameTr, ar.Name);
            if (ar.AdminLevel == "4" && nm.EndsWith(" İli", StringComparison.OrdinalIgnoreCase))
            {
                fail++;
                continue;
            }

            adminPolys.Add(new AdminPoly(ar.AdminLevel, nm, best));
            ok++;
        }

        Console.WriteLine($"   Admin polygon ok: {ok:n0}, fail: {fail:n0}");

        var cityPolys = adminPolys.Where(x => x.AdminLevel == "4").ToList();
        var districtPolys = adminPolys.Where(x => x.AdminLevel == "6").ToList();
        var neighPolys = adminPolys.Where(x => x.AdminLevel == "8").ToList();

        Console.WriteLine($"   Cities: {cityPolys.Count:n0} | Districts: {districtPolys.Count:n0} | Neighborhoods: {neighPolys.Count:n0}");

        
        Console.WriteLine("6) Hiyerarşi kuruluyor (containment) ...");

        var districtsByCity = new Dictionary<string, List<AdminPoly>>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in districtPolys)
        {
            var pt = d.Poly.Centroid;
            var city = cityPolys.FirstOrDefault(c => c.Poly.Contains(pt));
            if (city == null) continue;

            if (!districtsByCity.TryGetValue(city.Name, out var list))
                districtsByCity[city.Name] = list = new List<AdminPoly>();
            list.Add(d);
        }

        var neighByDistrict = new Dictionary<string, List<AdminPoly>>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in neighPolys)
        {
            var pt = n.Poly.Centroid;
            AdminPoly? dist = null;

            foreach (var d in districtPolys)
            {
                if (d.Poly.Contains(pt)) { dist = d; break; }
            }
            if (dist == null) continue;

            if (!neighByDistrict.TryGetValue(dist.Name, out var list))
                neighByDistrict[dist.Name] = list = new List<AdminPoly>();
            list.Add(n);
        }

        Console.WriteLine("7) Semt ilçelere dağıtılıyor ...");
        var semtByDistrict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        using (var fs = File.OpenRead(pbfPath))
        {
            var src = new PBFOsmStreamSource(fs);

            foreach (var osm in src)
            {
                if (osm is not Node n) continue;
                var nid = n.Id ?? 0;
                if (nid == 0 || !placeNodeIds.Contains(nid)) continue;

                if (n.Latitude == null || n.Longitude == null) continue;
                if (!TryGet(n.Tags!, "name", out var nm) || string.IsNullOrWhiteSpace(nm)) continue;

                var nmTr = TryGet(n.Tags!, "name:tr", out var ntr) ? ntr : null;
                var best = ChooseTr(nmTr, nm);

                var pt = gf.CreatePoint(new Coordinate(n.Longitude.Value, n.Latitude.Value));

                AdminPoly? dist = null;
                foreach (var d in districtPolys)
                {
                    if (d.Poly.Contains(pt)) { dist = d; break; }
                }
                if (dist == null) continue;

                if (!semtByDistrict.TryGetValue(dist.Name, out var list))
                    semtByDistrict[dist.Name] = list = new List<string>();
                list.Add(best);
            }
        }

        foreach (var k in semtByDistrict.Keys.ToList())
            semtByDistrict[k] = semtByDistrict[k].Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        Console.WriteLine("8) Sokaklar mahallelere dağıtılıyor ...");
        var streetsByNeighborhood = new Dictionary<string, List<(string Name, string Highway)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (wid, meta) in streetMeta)
        {
            if (!wayNodes.TryGetValue(wid, out var nids) || nids.Length < 2) continue;

            var coords = new List<Coordinate>(25);
            var step = Math.Max(1, nids.Length / 20);

            for (int i = 0; i < nids.Length; i += step)
                if (nodeCoords.TryGetValue(nids[i], out var c))
                    coords.Add(c);

            if (coords.Count == 0) continue;

            var avgX = coords.Average(c => c.X);
            var avgY = coords.Average(c => c.Y);

            var pt = gf.CreatePoint(new Coordinate(avgX, avgY));

            AdminPoly? neigh = null;
            foreach (var n in neighPolys)
            {
                if (n.Poly.Contains(pt)) { neigh = n; break; }
            }
            if (neigh == null) continue;

            if (!streetsByNeighborhood.TryGetValue(neigh.Name, out var list))
                streetsByNeighborhood[neigh.Name] = list = new List<(string, string)>();

            list.Add((meta.Name, meta.Highway));
        }

        foreach (var k in streetsByNeighborhood.Keys.ToList())
        {
            streetsByNeighborhood[k] = streetsByNeighborhood[k]
                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

     
        Console.WriteLine("9) İl bazlı JSON dosyaları yazılıyor ...");

        var json = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        var cityNames = districtsByCity.Keys
            .Where(x => !x.EndsWith(" İli", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int written = 0;

        foreach (var cityName in cityNames)
        {
            var districts = districtsByCity[cityName].OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var cityObj = new CityOut
            {
                City = cityName,
                Districts = new List<DistrictOut>()
            };

            foreach (var d in districts)
            {
                var distOut = new DistrictOut
                {
                    District = d.Name,
                    Semtler = semtByDistrict.TryGetValue(d.Name, out var semtList) ? semtList : new List<string>(),
                    Neighborhoods = new List<NeighborhoodOut>()
                };

                if (neighByDistrict.TryGetValue(d.Name, out var neighList))
                {
                    foreach (var n in neighList.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var nb = new NeighborhoodOut
                        {
                            Neighborhood = n.Name,
                            Streets = new List<StreetOut>()
                        };

                        if (streetsByNeighborhood.TryGetValue(n.Name, out var sList))
                        {
                            foreach (var s in sList)
                                nb.Streets.Add(new StreetOut { Name = s.Name, Type = s.Highway });
                        }

                        distOut.Neighborhoods.Add(nb);
                    }
                }

                cityObj.Districts.Add(distOut);
            }

            var fileSafe = MakeFileSafe(cityName) + ".json";
            var outPath = Path.Combine(outDir, fileSafe);
            await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(cityObj, json), Encoding.UTF8);

            Console.WriteLine($"   ✅ {cityName} -> {outPath}");
            written++;
        }

        Console.WriteLine($"\n✅ Bitti. Yazılan il dosyası: {written:n0}");
        Console.WriteLine($"Çıktı klasörü: {outDir}");
        Console.WriteLine("Kaynak: © OpenStreetMap contributors (ODbL)");
    }

  
    private static List<List<Coordinate>> StitchToRings(List<List<Coordinate>> segments)
    {
      

        var remaining = new List<List<Coordinate>>(segments.Where(s => s.Count >= 2));

        string Key(Coordinate c) => $"{c.X:F7},{c.Y:F7}";

        var rings = new List<List<Coordinate>>();

        while (remaining.Count > 0)
        {
           
            var chain = new List<Coordinate>(remaining[0]);
            remaining.RemoveAt(0);

            bool extended = true;
            while (extended)
            {
                extended = false;

                var head = chain[0];
                var tail = chain[^1];

                string headK = Key(head);
                string tailK = Key(tail);

                for (int i = 0; i < remaining.Count; i++)
                {
                    var seg = remaining[i];
                    var s0 = seg[0];
                    var s1 = seg[^1];

                    var s0K = Key(s0);
                    var s1K = Key(s1);

                    if (tailK == s0K)
                    {
                        chain.AddRange(seg.Skip(1));
                        remaining.RemoveAt(i);
                        extended = true;
                        break;
                    }
                    if (tailK == s1K)
                    {
                        seg.Reverse();
                        chain.AddRange(seg.Skip(1));
                        remaining.RemoveAt(i);
                        extended = true;
                        break;
                    }
                    if (s1K == headK)
                    {
                        chain.InsertRange(0, seg.Take(seg.Count - 1));
                        remaining.RemoveAt(i);
                        extended = true;
                        break;
                    }
                    if (s0K == headK)
                    {
                        seg.Reverse();
                        chain.InsertRange(0, seg.Take(seg.Count - 1));
                        remaining.RemoveAt(i);
                        extended = true;
                        break;
                    }
                }
            }

            if (chain.Count >= 4 && chain[0].Equals2D(chain[^1]))
                rings.Add(chain);
        }

        return rings;
    }

   
    private sealed class CityOut
    {
        public string City { get; set; } = "";
        public List<DistrictOut> Districts { get; set; } = new();
    }

    private sealed class DistrictOut
    {
        public string District { get; set; } = "";
        public List<string> Semtler { get; set; } = new();
        public List<NeighborhoodOut> Neighborhoods { get; set; } = new();
    }

    private sealed class NeighborhoodOut
    {
        public string Neighborhood { get; set; } = "";
        public List<StreetOut> Streets { get; set; } = new();
    }

    private sealed class StreetOut
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
    }

  
    private sealed record AdminRelationRaw(long RelId, string AdminLevel, string Name, string? NameTr, long[] OuterWayIds);
    private sealed record AdminPoly(string AdminLevel, string Name, Polygon Poly);

  
    static async Task DownloadAsync(string url, string path)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 50_000_000)
        {
            Console.WriteLine("   (Mevcut PBF var, tekrar indirmiyorum)");
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.Clear();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TrAddressHierarchy", "2.0"));

        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();

        await using var fs = File.Create(path);
        await resp.Content.CopyToAsync(fs);
    }

    static bool TryGet(TagsCollectionBase tags, string key, out string value)
    {
        value = "";
        if (!tags.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v)) return false;
        value = v;
        return true;
    }

    static string ChooseTr(string? tr, string fallback)
        => string.IsNullOrWhiteSpace(tr) ? fallback : tr!;

    static bool IsExplicitNonTurkey(TagsCollectionBase tags)
    {
        if (tags.TryGetValue("addr:country", out var ac) && !string.IsNullOrWhiteSpace(ac) && ac != "TR")
            return true;

        if (tags.TryGetValue("is_in:country", out var c) && !string.IsNullOrWhiteSpace(c) &&
            !c.Contains("Turkey", StringComparison.OrdinalIgnoreCase) &&
            !c.Contains("Türkiye", StringComparison.OrdinalIgnoreCase))
            return true;

        if (tags.TryGetValue("country_code", out var cc) && !string.IsNullOrWhiteSpace(cc) &&
            !cc.Equals("tr", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    static string MakeFileSafe(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (bad.Contains(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }
}
