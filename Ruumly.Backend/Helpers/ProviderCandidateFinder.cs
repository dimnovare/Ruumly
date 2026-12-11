using Microsoft.EntityFrameworkCore;
using Ruumly.Backend.Constants;
using Ruumly.Backend.Data;
using Ruumly.Backend.DTOs.Responses;
using Ruumly.Backend.Models;
using Ruumly.Backend.Models.Enums;

namespace Ruumly.Backend.Helpers;

public sealed record ProviderCandidateSearch(
    string? Query,
    bool AllEstonia,
    bool AllCategories,
    double RadiusKm,
    int Limit);

public static class ProviderCandidateFinder
{
    private const double EarthRadiusKm = 6371.0088;

    public static async Task<ProviderCandidateResponse> SearchAsync(
        RuumlyDbContext db,
        DemandLead lead,
        ProviderCandidateSearch search,
        CancellationToken ct = default)
    {
        // A business that asked us to stop contacting it is not a candidate for a
        // customer request. Filtered HERE, at the source, rather than at the send:
        // if it can still be picked it will eventually be shown to an admin as a
        // suggested match and mailed by hand, which breaks the promise just as
        // thoroughly as an automatic send would.
        var suppliers = await db.Suppliers
            .AsNoTracking()
            .Where(s => s.IsActive && s.MarketingOptOutAt == null)
            .Include(s => s.Listings.Where(l => l.IsActive))
            .ToListAsync(ct);

        var supplierIds = suppliers.Select(s => s.Id).ToList();
        var locations = await db.SupplierLocations
            .AsNoTracking()
            .Where(l => l.IsActive && supplierIds.Contains(l.SupplierId))
            .ToListAsync(ct);

        var contacted = await db.ProviderOutreaches
            .AsNoTracking()
            .Where(o => o.DemandLeadId == lead.Id)
            .GroupBy(o => o.SupplierId)
            .Select(g => new { SupplierId = g.Key, Last = g.Max(x => x.SentAt) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Last, ct);

        // WHERE the customer's town is — a different question from WHO we may
        // ask, so it reads every row we hold, active or not. See BuildAnchor.
        var places = await db.SupplierLocations
            .AsNoTracking()
            .Select(l => new PlacePoint(l.City, l.Lat, l.Lng, l.Supplier.Country))
            .ToListAsync(ct);
        places.AddRange(await db.Listings
            .AsNoTracking()
            .Select(l => new PlacePoint(l.City, l.Lat, l.Lng, l.Supplier.Country))
            .ToListAsync(ct));

        return BuildResponse(suppliers, locations, places, contacted, lead, search);
    }

    /// <summary>A provider row reduced to the one thing the anchor needs from it: a place.</summary>
    private sealed record PlacePoint(string? City, double Lat, double Lng, string? Country);

    internal static double HaversineKm(double lat1, double lng1, double lat2, double lng2)
    {
        static double Rad(double value) => value * Math.PI / 180d;
        var dLat = Rad(lat2 - lat1);
        var dLng = Rad(lng2 - lng1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2)
              + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2))
              * Math.Pow(Math.Sin(dLng / 2), 2);
        return EarthRadiusKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static ProviderCandidateResponse BuildResponse(
        IReadOnlyList<Supplier> suppliers,
        IReadOnlyList<SupplierLocation> locations,
        IReadOnlyList<PlacePoint> places,
        IReadOnlyDictionary<Guid, DateTime> contacted,
        DemandLead lead,
        ProviderCandidateSearch search)
    {
        var supplierLocations = locations
            .GroupBy(l => l.SupplierId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var matchingSuppliers = suppliers
            .Where(s => MatchesCategory(s, lead, search.AllCategories))
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .ToList();

        // The anchor answers "where IS this town?", which has nothing to do with
        // what the customer wants done there — so it is built from EVERY row we
        // hold in the town, not only the ones offering this service, and not only
        // the active ones. Built from matching suppliers only, a town with no
        // in-town provider of the requested service had no anchor at all, and
        // with no anchor the nearby search keeps nothing at ANY radius: the
        // 25 -> 50 -> 100 km ladder re-searched around nothing three times. That
        // is how two Valga requests (2026-09-29 warehouse, 2026-10-19 van rental)
        // reached zero providers while twelve van rentals sat within 100 km.
        // Built from ACTIVE rows only, the same thing happened again once the
        // 2026-11-13 clean-up switched off every Saldus row (no email): the
        // 2026-12-10 Saldus → Priekule move could not be searched from Saldus at
        // all, while an active mover sat 53 km away. A deactivated company's
        // address is still a true fact about where the town is. Candidates are
        // still drawn only from matchingSuppliers below; this widens where we
        // look FROM, never who we ask.
        var anchor = BuildAnchor(places, lead.City, lead.Language);
        var candidates = matchingSuppliers
            .Select(s => BuildCandidate(
                s,
                supplierLocations.GetValueOrDefault(s.Id, []),
                // The contacted map holds non-nullable DateTime, so GetValueOrDefault
                // returns DateTime.MinValue (NOT null) for a never-contacted supplier —
                // which BuildCandidate would then read as alreadyContacted=true for every
                // provider on a fresh lead. Only pass a real timestamp when a row exists.
                contacted.TryGetValue(s.Id, out var lastOutreach) ? lastOutreach : (DateTime?)null,
                lead,
                search,
                anchor))
            .Where(c => MatchesQuery(c, search.Query))
            .ToList();

        // A provider's own service area beats any search radius, including the
        // all-Estonia view: it is a promise made to the provider, not a ranking
        // preference. In-town requests always pass; without a measurable
        // distance a limited provider is left out rather than guessed in.
        var maxDistance = matchingSuppliers
            .Where(s => s.MaxServiceDistanceKm is > 0)
            .ToDictionary(s => s.Id, s => (double)s.MaxServiceDistanceKm!.Value);
        if (maxDistance.Count > 0)
        {
            candidates = candidates
                .Where(c => !maxDistance.TryGetValue(c.Item.SupplierId, out var limit)
                            || c.Item.IsExactCity
                            || (c.Item.DistanceKm is { } km && km <= limit))
                .ToList();
        }

        if (!search.AllEstonia)
        {
            candidates = anchor is not null
                ? candidates.Where(c => c.Item.IsExactCity || (c.Item.DistanceKm is { } distance && distance <= search.RadiusKm)).ToList()
                : candidates.Where(c => c.Item.IsExactCity || !string.IsNullOrWhiteSpace(search.Query)).ToList();
        }

        candidates = candidates
            .OrderByDescending(c => c.Item.IsExactCity)
            .ThenBy(c => c.Item.DistanceKm ?? double.MaxValue)
            .ThenBy(c => c.Item.SupplierName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var total = candidates.Count;
        return new ProviderCandidateResponse(
            candidates.Take(search.Limit).Select(c => c.Item).ToList(),
            total,
            search.AllEstonia ? "all" : "nearby",
            search.RadiusKm,
            anchor);
    }

    private static CandidateRow BuildCandidate(
        Supplier supplier,
        IReadOnlyList<SupplierLocation> locations,
        DateTime? lastOutreachAt,
        DemandLead lead,
        ProviderCandidateSearch search,
        ProviderCandidateAnchorDto? anchor)
    {
        var matchingListings = supplier.Listings
            .Where(l => l.IsActive && MatchesListingCategory(l, lead.Category, search.AllCategories))
            .OrderByDescending(l => IsExactCity(l.City, lead.City))
            .ThenByDescending(l => l.UpdatedAt)
            .ThenBy(l => l.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var locationRows = locations
            .Select(l => new CandidateLocation(l.Id, l.Name, l.City, l.Address, l.Lat, l.Lng))
            .ToList();
        if (locationRows.Count == 0 && matchingListings.FirstOrDefault() is { } fallbackListing)
        {
            locationRows.Add(new CandidateLocation(
                fallbackListing.LocationId,
                fallbackListing.Title,
                fallbackListing.City,
                fallbackListing.Address,
                fallbackListing.Lat,
                fallbackListing.Lng));
        }

        var rankedLocations = locationRows
            .Select(l => l with { DistanceKm = Distance(l.Lat, l.Lng, anchor) })
            .OrderByDescending(l => anchor is null && IsExactCity(l.City, lead.City))
            .ThenBy(l => l.DistanceKm ?? double.MaxValue)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var primary = rankedLocations.FirstOrDefault();
        var primaryListing = primary is null
            ? matchingListings.FirstOrDefault()
            : matchingListings
                .OrderByDescending(l => l.LocationId == primary.Id)
                .ThenByDescending(l => IsExactCity(l.City, lead.City))
                .ThenByDescending(l => l.UpdatedAt)
                .ThenBy(l => l.Title, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        var serviceTypes = ServiceCategories.ParseServiceTypes(supplier.ServiceTypesJson);

        var item = new ProviderCandidateDto(
            supplier.Id,
            supplier.Name,
            supplier.ContactEmail,
            supplier.ContactPhone,
            serviceTypes,
            primary?.Id,
            primary?.Name,
            primary?.City,
            primary?.Address,
            ValidCoordinate(primary?.Lat, primary?.Lng) ? primary!.Lat : null,
            ValidCoordinate(primary?.Lat, primary?.Lng) ? primary!.Lng : null,
            primary?.DistanceKm,
            // "In town" passes every radius, so a name match alone is not enough
            // once we know where the town is: Priekulė (LT, next to Klaipėda)
            // folds to the same name as Priekule (LV), 100 km away. A row far
            // from the anchor is a namesake, not a neighbour.
            primary is not null && IsExactCity(primary.City, lead.City)
                && (primary.DistanceKm is null || primary.DistanceKm <= SameTownKm),
            primaryListing?.Id,
            primaryListing?.Title,
            primaryListing?.PriceFrom,
            primaryListing?.PriceUnit,
            lastOutreachAt is not null,
            lastOutreachAt,
            supplier.ContactEmailUnusable,
            supplier.ContactEmailBouncedAt,
            supplier.ServesConsumers,
            supplier.ServesRecurring,
            rankedLocations.Skip(1).Where(l => l.Id is not null).Select(l => new ProviderCandidateLocationDto(
                l.Id!.Value,
                l.Name,
                l.City,
                l.Address,
                ValidCoordinate(l.Lat, l.Lng) ? l.Lat : null,
                ValidCoordinate(l.Lat, l.Lng) ? l.Lng : null,
                l.DistanceKm)).ToList());

        return new CandidateRow(item, rankedLocations);
    }

    private static bool MatchesCategory(Supplier supplier, DemandLead lead, bool allCategories)
    {
        if (allCategories || lead.Category == DemandLeadCategory.Any) return true;

        var hasListing = supplier.Listings.Any(l => l.IsActive && MatchesListingCategory(l, lead.Category, false));
        var slug = ServiceCategories.SlugFor(lead.Category);
        // ServiceTypesJson is a CAPABILITY declaration ("this partner does moving"),
        // while IsDirectoryListing is only PROVENANCE (imported vs. hand-added) and
        // decides how the public profile renders. Gating capability on provenance
        // made every partner added through the admin form invisible to every lead,
        // however complete the row looked. Declared services count either way.
        var hasDeclaredService = ServiceCategories.ParseServiceTypes(supplier.ServiceTypesJson)
            .Contains(slug, StringComparer.OrdinalIgnoreCase);
        return hasListing || hasDeclaredService;
    }

    private static bool MatchesListingCategory(Listing listing, DemandLeadCategory category, bool allCategories) =>
        allCategories || category == DemandLeadCategory.Any || category switch
        {
            DemandLeadCategory.Warehouse => listing.Type == ListingType.Warehouse,
            DemandLeadCategory.Moving => listing.Type == ListingType.Moving,
            DemandLeadCategory.Trailer => listing.Type == ListingType.Trailer,
            _ => false,
        };

    /// <summary>
    /// How far from the anchor a row may sit and still count as IN the town.
    /// Generous enough for Rīga's or Tallinn's spread, far short of the
    /// ~100 km between the Baltic namesake towns.
    /// </summary>
    private const double SameTownKm = 30d;

    private static ProviderCandidateAnchorDto? BuildAnchor(
        IReadOnlyList<PlacePoint> places,
        string leadCity,
        string? leadLanguage)
    {
        var inTown = places
            .Where(p => ValidCoordinate(p.Lat, p.Lng) && IsExactCity(p.City, leadCity))
            .ToList();
        if (inTown.Count == 0) return null;

        // CityMatcher folds diacritics on purpose (Riga = Rīga), which also
        // folds two different towns into one: Priekule (LV) and Priekulė (LT,
        // beside Klaipėda) are ~100 km apart. Averaged together they put the
        // anchor in a field between them; left as they were, the 2026-12-10
        // Saldus → Priekule move was searched from Lithuania and mailed three
        // Klaipėda movers. One country's rows, never a blend.
        var countries = inTown.Select(p => CountryKey(p.Country)).Distinct().ToList();
        if (countries.Count > 1)
        {
            var country = PickCountry(inTown, countries, leadCity, leadLanguage);
            inTown = inTown.Where(p => CountryKey(p.Country) == country).ToList();
        }

        return new ProviderCandidateAnchorDto(
            inTown.Average(p => p.Lat),
            inTown.Average(p => p.Lng));
    }

    /// <summary>
    /// Which country's town the customer meant, when the name exists in more
    /// than one. Strongest evidence first:
    ///   1. A name typed WITH diacritics, spelled exactly like one country's
    ///      rows — people drop marks they lack on their keyboard, they do not
    ///      add marks that belong to another language.
    ///   2. The language the customer wrote in (lv → LV, lt → LT, et → EE).
    ///   3. A plain-letters name spelled exactly like one country's rows.
    ///   4. Where we hold the most rows.
    /// </summary>
    private static string PickCountry(
        IReadOnlyList<PlacePoint> inTown,
        IReadOnlyList<string> countries,
        string leadCity,
        string? leadLanguage)
    {
        var typed = leadCity.Trim();
        var spelledAsTyped = inTown
            .Where(p => string.Equals(p.City?.Trim(), typed, StringComparison.OrdinalIgnoreCase))
            .Select(p => CountryKey(p.Country))
            .Distinct()
            .ToList();

        if (HasDiacritics(typed) && spelledAsTyped.Count == 1)
            return spelledAsTyped[0];

        var byLanguage = (leadLanguage ?? "").Trim().ToLowerInvariant() switch
        {
            "lv" => "LV",
            "lt" => "LT",
            "et" => "EE",
            _    => null,
        };
        if (byLanguage is not null && countries.Contains(byLanguage))
            return byLanguage;

        if (spelledAsTyped.Count == 1)
            return spelledAsTyped[0];

        return inTown
            .GroupBy(p => CountryKey(p.Country))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .First().Key;
    }

    private static string CountryKey(string? country) =>
        (country ?? "").Trim().ToUpperInvariant();

    private static bool HasDiacritics(string value) =>
        value.Normalize(System.Text.NormalizationForm.FormD)
            .Any(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch)
                       == System.Globalization.UnicodeCategory.NonSpacingMark)
        || value.IndexOfAny(['õ', 'Õ', 'ø', 'Ø', 'å', 'Å', 'æ', 'Æ', 'ß']) >= 0;

    private static bool MatchesQuery(CandidateRow candidate, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        return Contains(candidate.Item.SupplierName, query)
            || Contains(candidate.Item.ContactEmail, query)
            || Contains(candidate.Item.ContactPhone, query)
            || candidate.Locations.Any(l => Contains(l.Name, query)
                                            || Contains(l.City, query)
                                            || Contains(l.Address, query));
    }

    private static bool Contains(string? value, string query) =>
        value?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

    private static double? Distance(double? lat, double? lng, ProviderCandidateAnchorDto? anchor) =>
        anchor is not null && ValidCoordinate(lat, lng)
            ? Math.Round(HaversineKm(anchor.Lat, anchor.Lng, lat!.Value, lng!.Value), 1)
            : null;

    private static bool ValidCoordinate(double? lat, double? lng) =>
        lat is >= -90 and <= 90
        && lng is >= -180 and <= 180
        && (lat != 0 || lng != 0);

    /// <summary>
    /// Whether a provider row sits in the city the customer asked about.
    ///
    /// This is the hinge of the whole fan-out, not a cosmetic comparison: the
    /// geographic anchor is built ONLY from rows that pass it, and with no
    /// anchor the nearby search keeps nothing, so a miss here means the
    /// automatic outreach mails nobody and the 25 → 50 → 100 km widening cannot
    /// help — each pass re-derives the same null anchor.
    ///
    /// It was OrdinalIgnoreCase equality until 2026-08-13, which forgave case
    /// and nothing else. Against production that silently returned zero
    /// providers for "Таллинн" (Ruumly's own Russian intake placeholder),
    /// "Harjumaa" (the region its own hint text invites) and "Riga" without the
    /// macron. See <see cref="CityMatcher"/>.
    /// </summary>
    private static bool IsExactCity(string? city, string leadCity) =>
        CityMatcher.IsSameCity(city, leadCity);

    private sealed record CandidateRow(ProviderCandidateDto Item, IReadOnlyList<CandidateLocation> Locations);

    private sealed record CandidateLocation(
        Guid? Id,
        string Name,
        string City,
        string Address,
        double? Lat,
        double? Lng,
        double? DistanceKm = null);
}
