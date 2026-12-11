using FluentAssertions;
using Ruumly.Backend.Data;
using Ruumly.Backend.DTOs.Responses;
using Ruumly.Backend.Helpers;
using Ruumly.Backend.Models;
using Ruumly.Backend.Models.Enums;
using Ruumly.Backend.Services.Interfaces;

namespace Ruumly.Backend.Tests;

/// <summary>
/// WHERE a customer's town is, for the provider search — pinned by the
/// 2026-12-10 Saldus → Priekule move (lv customer), which was mailed to three
/// Klaipėda movers and no Latvian one. Two faults compounded:
///
///  1. The anchor came from ACTIVE rows only. The 2026-11-13 clean-up switched
///     off every Saldus row (no email), so Saldus had no anchor and the search
///     from the origin found nobody — while an active mover sat 53 km away in
///     Tukums.
///  2. Town names are compared with diacritics folded (Riga = Rīga), so the
///     destination "Priekule" (LV) matched an active row in Priekulė (LT),
///     beside Klaipėda, ~100 km away — and the search ran from Lithuania.
///
/// Real coordinates throughout: the distances are the point.
/// </summary>
public class CrossBorderTownAnchorTests
{
    private sealed class CapturingEmailQueue : IBackgroundEmailQueue
    {
        public List<string> To { get; } = [];
        public void EnqueueEmail(string to, string subject, string textBody, string? htmlBody = null) => To.Add(to);
        public void EnqueueEmail(string to, string subject, string textBody, string? htmlBody, string? replyTo) => To.Add(to);
        public void EnqueueVerificationEmail(Guid userId) { }
    }

    private const double SaldusLat       = 56.6636, SaldusLng       = 22.4881;
    private const double TukumsLat       = 56.9670, TukumsLng       = 23.1550; // ~53 km from Saldus
    private const double PriekuleLvLat   = 56.4464, PriekuleLvLng   = 21.6012;
    private const double PriekuleLtLat   = 55.5621, PriekuleLtLng   = 21.3086; // ~100 km from Priekule LV
    private const double KlaipedaLat     = 55.7467, KlaipedaLng     = 21.1322; // ~23 km from Priekulė LT, ~85 km from Priekule LV

    private static Supplier Seed(
        RuumlyDbContext db, string name, string country, string city, double lat, double lng,
        string services, bool active, string? email)
    {
        var supplier = new Supplier
        {
            Id = Guid.NewGuid(), Name = name, ContactName = "C",
            ContactEmail = email ?? "", ContactPhone = "1",
            IsActive = active, Country = country, IsDirectoryListing = true,
            ServiceTypesJson = services,
        };
        db.Suppliers.Add(supplier);
        db.SupplierLocations.Add(new SupplierLocation
        {
            Id = Guid.NewGuid(), SupplierId = supplier.Id, Supplier = supplier,
            Name = name, City = city, Country = country, Lat = lat, Lng = lng,
            IsActive = active,
        });
        return supplier;
    }

    private static DemandLead Lead(
        RuumlyDbContext db, string city, string? toCity, string language)
    {
        var lead = new DemandLead
        {
            Id = Guid.NewGuid(), Email = "cust@x.lv", City = city, ToCity = toCity,
            Category = DemandLeadCategory.Moving, Language = language, Source = "concierge",
            Status = DemandLeadStatus.New, CreatedAt = DateTime.UtcNow,
        };
        db.DemandLeads.Add(lead);
        return lead;
    }

    /// <summary>
    /// The Priekule fixture: the LV town known only through a switched-off
    /// row, the LT namesake through an active petrol station (trailer rental),
    /// and movers on the Lithuanian side — one IN Priekulė, one in Klaipėda.
    /// </summary>
    private static void SeedPriekuleNamesakes(RuumlyDbContext db)
    {
        Seed(db, "SL Cleaning", "LV", "Priekule", PriekuleLvLat, PriekuleLvLng,
            """["cleaning"]""", active: false, email: null);
        Seed(db, "Baltic Petroleum Priekulė", "LT", "Priekulė", PriekuleLtLat, PriekuleLtLng,
            """["trailer"]""", active: true, email: "station@x.lt");
        Seed(db, "Priekulė Movers", "LT", "Priekulė", PriekuleLtLat + 0.01, PriekuleLtLng,
            """["moving"]""", active: true, email: "priekule-movers@x.lt");
        Seed(db, "Klaipėda Movers", "LT", "Klaipėda", KlaipedaLat, KlaipedaLng,
            """["moving"]""", active: true, email: "klaipeda@x.lt");
    }

    private static Task<ProviderCandidateResponse> Search(RuumlyDbContext db, DemandLead lead, double radiusKm) =>
        ProviderCandidateFinder.SearchAsync(db, lead,
            new ProviderCandidateSearch(Query: null, AllEstonia: false, AllCategories: false, RadiusKm: radiusKm, Limit: 50));

    [Fact]
    public async Task TownWhoseEveryRowIsSwitchedOff_StillAnchorsTheSearch()
    {
        var db = TestDbContext.Create();
        Seed(db, "ADE Truck", "LV", "Saldus", SaldusLat, SaldusLng,
            """["moving"]""", active: false, email: null);
        Seed(db, "FS Noma", "LV", "Tukums", TukumsLat, TukumsLng,
            """["moving"]""", active: true, email: "info@fsnoma.test");
        var lead = Lead(db, "Saldus", null, "lv");
        await db.SaveChangesAsync();

        var result = await Search(db, lead, 100);

        result.Anchor.Should().NotBeNull("a switched-off company's address still says where Saldus is");
        result.Items.Select(i => i.SupplierName).Should().Equal(new[] { "FS Noma" },
            "the inactive in-town row anchors the search but is never itself a candidate");
    }

    [Fact]
    public async Task LatvianCustomer_TownSharedWithLithuania_IsSearchedFromLatvia()
    {
        var db = TestDbContext.Create();
        SeedPriekuleNamesakes(db);
        var lead = Lead(db, "Priekule", null, "lv");
        await db.SaveChangesAsync();

        var result = await Search(db, lead, 25);

        result.Anchor!.Lat.Should().BeApproximately(PriekuleLvLat, 0.001,
            "the LV row decides the anchor — never the LT namesake, and never a blend of both");
        result.Items.Should().BeEmpty(
            "every mover here is in or near Priekulė LT, ~100 km away, and a namesake is not a neighbour");
    }

    [Fact]
    public async Task LithuanianCustomer_SameName_IsSearchedFromLithuania()
    {
        var db = TestDbContext.Create();
        SeedPriekuleNamesakes(db);
        var lead = Lead(db, "Priekule", null, "lt");
        await db.SaveChangesAsync();

        var result = await Search(db, lead, 25);

        result.Anchor!.Lat.Should().BeApproximately(PriekuleLtLat, 0.01);
        result.Items.Select(i => i.SupplierName).Should().BeEquivalentTo(new[] { "Priekulė Movers", "Klaipėda Movers" });
        result.Items.Single(i => i.SupplierName == "Priekulė Movers").IsExactCity.Should().BeTrue();
    }

    [Fact]
    public async Task NameTypedWithDiacritics_PicksThatSpellingsCountry_OverTheLanguage()
    {
        var db = TestDbContext.Create();
        SeedPriekuleNamesakes(db);
        // A Latvian-language customer who typed the Lithuanian spelling means
        // the Lithuanian town: nobody adds an ė that is not in the name.
        var lead = Lead(db, "Priekulė", null, "lv");
        await db.SaveChangesAsync();

        var result = await Search(db, lead, 25);

        result.Anchor!.Lat.Should().BeApproximately(PriekuleLtLat, 0.01);
    }

    [Fact]
    public async Task SaldusToPriekuleMove_ReachesTheLatvianMover()
    {
        // The incident end to end, through the automatic fan-out.
        var db = TestDbContext.Create();
        SeedPriekuleNamesakes(db);
        Seed(db, "ADE Truck", "LV", "Saldus", SaldusLat, SaldusLng,
            """["moving"]""", active: false, email: null);
        Seed(db, "FS Noma", "LV", "Tukums", TukumsLat, TukumsLng,
            """["moving"]""", active: true, email: "info@fsnoma.test");
        var lead = Lead(db, "Saldus", "Priekule", "lv");
        await db.SaveChangesAsync();

        var queue = new CapturingEmailQueue();
        await TestServices.Outreach(db, queue).AutoFanOutAsync(lead);

        // Before the fix: Saldus had no anchor (every row switched off) and
        // "Priekule" anchored in Lithuania, so only the two LT movers were mailed.
        queue.To.Should().Contain("info@fsnoma.test",
            "the only Latvian mover within 100 km of either end of a Latvian move");
    }
}
