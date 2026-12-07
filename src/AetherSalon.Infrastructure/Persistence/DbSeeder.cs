using AetherSalon.Application.Abstractions;
using AetherSalon.Application.Calculations;
using AetherSalon.Application.Settings;
using AetherSalon.Domain.Common;
using AetherSalon.Domain.Entities;
using AetherSalon.Domain.Enums;
using AetherSalon.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace AetherSalon.Infrastructure.Persistence;

/// <summary>
/// Creates the schema and, on first run, a realistic demo salon (staff, menu, products, clients and
/// 60 days of trading history) so every screen and report has data to show.
/// </summary>
public static class DbSeeder
{
    public static async Task InitializeAsync(AppDbContext db, IPinHasher hasher, bool seedDemo, DateTime now, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        if (await db.Branches.AnyAsync(ct)) return;

        db.JournalChanges = false;
        var branch = new Branch
        {
            Name = "AetherSalon · Main Street", Code = "MAIN", BusinessType = BusinessType.MultiService, IsHeadOffice = true,
            Address = "24 Main Street, Springfield", Phone = "+1 555 0100", Email = "hello@aethersalon.app", TaxNumber = "TX-4402-1188",
            OpensAt = new TimeSpan(9, 0, 0), ClosesAt = new TimeSpan(19, 0, 0)
        };
        db.Branches.Add(branch);

        var roles = DefaultRoles.Create().ToDictionary(r => r.Name);
        db.Roles.AddRange(roles.Values);

        var settings = new BusinessSettings();
        foreach (var p in typeof(BusinessSettings).GetProperties().Where(p => p.CanWrite))
            db.Settings.Add(new AppSetting { Key = p.Name, Value = System.Text.Json.JsonSerializer.Serialize(p.GetValue(settings), p.PropertyType) });

        if (!seedDemo)
        {
            var (hash, salt) = hasher.Hash("1111");
            db.Staff.Add(new Staff { FirstName = "Owner", LastName = "", Title = "Owner", RoleId = roles[DefaultRoles.Owner].Id, PinHash = hash, PinSalt = salt, IsBookable = false });
            await db.SaveChangesAsync(ct);
            return;
        }

        var rnd = new Random(42);
        var today = now.Date;

        // ── Commission plans ──
        var senior = new CommissionPlan { Name = "Senior 45%", DefaultServiceRate = 0.45m, DefaultRetailRate = 0.12m, DeductBackbarCost = true };
        var tiered = new CommissionPlan
        {
            Name = "Stylist tiered (stepped)", DefaultServiceRate = 0.35m, DefaultRetailRate = 0.10m, TierMode = TierMode.Stepped,
            Tiers =
            {
                new CommissionTier { AppliesTo = TierAppliesTo.Services, Threshold = 0, Rate = 0.35m },
                new CommissionTier { AppliesTo = TierAppliesTo.Services, Threshold = 3000, Rate = 0.40m },
                new CommissionTier { AppliesTo = TierAppliesTo.Services, Threshold = 6000, Rate = 0.45m }
            }
        };
        var barberPlan = new CommissionPlan { Name = "Barber 50%", DefaultServiceRate = 0.50m, DefaultRetailRate = 0.15m };
        var juniorPlan = new CommissionPlan { Name = "Junior 30%", DefaultServiceRate = 0.30m, DefaultRetailRate = 0.10m };
        var deskPlan = new CommissionPlan { Name = "Front desk retail", DefaultServiceRate = 0, DefaultRetailRate = 0.05m };
        db.CommissionPlans.AddRange(senior, tiered, barberPlan, juniorPlan, deskPlan);

        // ── Staff ──
        Staff MakeStaff(string first, string last, string title, string role, string pin, string color, bool bookable, CommissionPlan? plan, int order, decimal hourly, DayOfWeek? dayOff = DayOfWeek.Sunday)
        {
            var (hash, salt) = hasher.Hash(pin);
            var s = new Staff
            {
                FirstName = first, LastName = last, Title = title, RoleId = roles[role].Id, PinHash = hash, PinSalt = salt, Color = color,
                IsBookable = bookable, CommissionPlanId = plan?.Id, SortOrder = order, HourlyRate = hourly,
                Phone = $"+1 555 01{order:00}", Email = $"{first.ToLower()}@aethersalon.app"
            };
            foreach (var d in Enum.GetValues<DayOfWeek>())
                s.WorkingHours.Add(new StaffWorkingHours
                {
                    StaffId = s.Id, Day = d, IsWorking = d != DayOfWeek.Sunday && d != dayOff,
                    Start = new TimeSpan(d == DayOfWeek.Saturday ? 8 : 9, 0, 0), End = new TimeSpan(d == DayOfWeek.Thursday ? 20 : 18, 0, 0)
                });
            return s;
        }

        var ava = MakeStaff("Ava", "Laurent", "Creative Director", DefaultRoles.Owner, "1111", "#8B6FD6", true, senior, 1, 0);
        var marcus = MakeStaff("Marcus", "Chen", "Salon Manager · Senior Stylist", DefaultRoles.Manager, "2222", "#4F8FD6", true, senior, 2, 18, DayOfWeek.Monday);
        var sofia = MakeStaff("Sofia", "Reyes", "Front Desk", DefaultRoles.Receptionist, "3333", "#D68FB0", false, deskPlan, 8, 16);
        var priya = MakeStaff("Priya", "Nair", "Senior Colourist", DefaultRoles.SeniorStylist, "4444", "#D6845E", true, senior, 3, 0, DayOfWeek.Tuesday);
        var jordan = MakeStaff("Jordan", "Blake", "Master Barber", DefaultRoles.Stylist, "5555", "#3FA38A", true, barberPlan, 4, 0, DayOfWeek.Wednesday);
        var mia = MakeStaff("Mia", "Thompson", "Stylist", DefaultRoles.Stylist, "6666", "#C9A24A", true, tiered, 5, 0);
        var elena = MakeStaff("Elena", "Rossi", "Spa Therapist", DefaultRoles.Stylist, "8888", "#5EAFC9", true, tiered, 6, 0, DayOfWeek.Monday);
        var leo = MakeStaff("Leo", "Park", "Assistant", DefaultRoles.Assistant, "7777", "#9AA3B5", true, juniorPlan, 7, 15);
        var staff = new[] { ava, marcus, sofia, priya, jordan, mia, elena, leo };
        db.Staff.AddRange(staff);

        // ── Suppliers & products ──
        var luxe = new Supplier { Name = "Luxe Pro Distribution", ContactPerson = "Hannah Ortiz", Phone = "+1 555 2200", Email = "orders@luxepro.example", LeadTimeDays = 4, PaymentTerms = "30 days" };
        var barberCo = new Supplier { Name = "Barber Supply Co.", ContactPerson = "Dev Malik", Phone = "+1 555 3300", Email = "sales@barbersupply.example", LeadTimeDays = 3, PaymentTerms = "14 days" };
        var spaEss = new Supplier { Name = "Spa Essentials", ContactPerson = "Grace Lin", Phone = "+1 555 4400", Email = "hello@spaessentials.example", LeadTimeDays = 7, PaymentTerms = "COD" };
        db.Suppliers.AddRange(luxe, barberCo, spaEss);

        Product Retail(string name, string brand, string cat, decimal cost, decimal price, decimal onHand, decimal reorder, Supplier sup, string sku) => new()
        {
            Name = name, Brand = brand, Category = cat, Kind = ProductKind.Retail, BaseUnit = "pcs", ContainerSize = 1, CostPrice = cost,
            RetailPrice = price, TaxRate = 0.08m, QuantityOnHand = onHand, ReorderLevel = reorder, SupplierId = sup.Id, Sku = sku, Barcode = "0" + sku.GetHashCode().ToString("D9")[^9..].Replace("-", "1") + "1"
        };
        Product Backbar(string name, string brand, string cat, string unit, decimal size, decimal cost, decimal containers, decimal reorderContainers, Supplier sup, string sku) => new()
        {
            Name = name, Brand = brand, Category = cat, Kind = ProductKind.Backbar, BaseUnit = unit, ContainerSize = size, CostPrice = cost,
            QuantityOnHand = containers * size, ReorderLevel = reorderContainers * size, SupplierId = sup.Id, Sku = sku
        };

        var retail = new List<Product>
        {
            Retail("Hydra Silk Shampoo 300ml", "Aether Pro", "Shampoo", 9.5m, 26, 18, 6, luxe, "AP-SH-300"),
            Retail("Hydra Silk Conditioner 300ml", "Aether Pro", "Conditioner", 10m, 28, 14, 6, luxe, "AP-CO-300"),
            Retail("Bond Repair Mask 200ml", "Aether Pro", "Treatment", 14m, 42, 9, 4, luxe, "AP-MK-200"),
            Retail("Argan Glow Oil 100ml", "Lumière", "Styling", 12m, 38, 11, 4, luxe, "LU-OIL-100"),
            Retail("Heat Shield Spray 150ml", "Lumière", "Styling", 7m, 24, 3, 5, luxe, "LU-HS-150"),
            Retail("Purple Toning Shampoo 250ml", "Lumière", "Shampoo", 8.5m, 27, 7, 4, luxe, "LU-PS-250"),
            Retail("Matte Clay Pomade 85g", "Northcut", "Barber", 6m, 22, 16, 6, barberCo, "NC-POM-85"),
            Retail("Beard Oil Cedar 30ml", "Northcut", "Barber", 5m, 19, 2, 5, barberCo, "NC-BO-30"),
            Retail("Sea Salt Texture Spray", "Northcut", "Barber", 6.5m, 21, 12, 4, barberCo, "NC-SS-200"),
            Retail("Rose Hydrating Serum 30ml", "Serene Skin", "Skincare", 15m, 48, 8, 3, spaEss, "SS-SR-30"),
            Retail("Calming Night Cream 50ml", "Serene Skin", "Skincare", 17m, 54, 5, 3, spaEss, "SS-NC-50"),
            Retail("Cuticle Oil Pen", "Serene Skin", "Nails", 3m, 14, 20, 6, spaEss, "SS-CO-PEN"),
        };
        var colourTube = Backbar("Permanent Colour 60g (assorted)", "Aether Pro", "Colour", "g", 60, 7.2m, 48, 12, luxe, "AP-COL-60");
        var developer = Backbar("Cream Developer 20 vol 1L", "Aether Pro", "Colour", "ml", 1000, 11m, 6, 2, luxe, "AP-DEV-1L");
        var lightener = Backbar("Blonde Lightener 500g", "Aether Pro", "Colour", "g", 500, 24m, 4, 1, luxe, "AP-LIGHT-500");
        var bbShampoo = Backbar("Backbar Shampoo 5L", "Aether Pro", "Wash", "ml", 5000, 38m, 3, 1, luxe, "AP-BB-SH-5L");
        var bbConditioner = Backbar("Backbar Conditioner 5L", "Aether Pro", "Wash", "ml", 5000, 42m, 2, 1, luxe, "AP-BB-CO-5L");
        var foils = Backbar("Foil Sheets (box of 500)", "Generic", "Sundries", "pcs", 500, 18m, 3, 1, luxe, "GEN-FOIL-500");
        var bondBuilder = Backbar("Bond Builder Additive 500ml", "Aether Pro", "Treatment", "ml", 500, 65m, 2, 1, luxe, "AP-BOND-500");
        var shaveGel = Backbar("Clear Shave Gel 1L", "Northcut", "Barber", "ml", 1000, 16m, 3, 1, barberCo, "NC-GEL-1L");
        var massageOil = Backbar("Massage Oil 1L", "Serene Skin", "Spa", "ml", 1000, 22m, 2, 1, spaEss, "SS-MO-1L");
        var facialMask = Backbar("Clay Facial Mask 500ml", "Serene Skin", "Spa", "ml", 500, 30m, 1, 1, spaEss, "SS-FM-500");
        var gelPolish = Backbar("Gel Polish Kit (15ml)", "Serene Skin", "Nails", "ml", 15, 9m, 10, 3, spaEss, "SS-GEL-15");
        var waxPot = Backbar("Hard Wax 800g", "Serene Skin", "Brows", "g", 800, 19m, 2, 1, spaEss, "SS-WAX-800");
        var backbar = new List<Product> { colourTube, developer, lightener, bbShampoo, bbConditioner, foils, bondBuilder, shaveGel, massageOil, facialMask, gelPolish, waxPot };
        db.Products.AddRange(retail);
        db.Products.AddRange(backbar);

        // ── Menu ──
        var cats = new[]
        {
            new ServiceCategory { Name = "Cut & Style", Color = "#8B6FD6", Icon = "", SortOrder = 1 },
            new ServiceCategory { Name = "Colour", Color = "#D6845E", Icon = "", SortOrder = 2 },
            new ServiceCategory { Name = "Treatments", Color = "#5EAFC9", Icon = "", SortOrder = 3 },
            new ServiceCategory { Name = "Barbering", Color = "#3FA38A", Icon = "", SortOrder = 4 },
            new ServiceCategory { Name = "Spa & Skin", Color = "#7FB27F", Icon = "", SortOrder = 5 },
            new ServiceCategory { Name = "Nails & Brows", Color = "#D68FB0", Icon = "", SortOrder = 6 },
        };
        db.ServiceCategories.AddRange(cats);

        Service Svc(ServiceCategory c, string name, decimal price, int duration, int rebook, int procOffset = 0, int proc = 0, bool deposit = false, params (Product P, decimal Q)[] usage)
        {
            var s = new Service
            {
                Name = name, CategoryId = c.Id, Price = price, TaxRate = 0.08m, DurationMinutes = duration, RebookIntervalDays = rebook,
                ProcessingOffsetMinutes = procOffset, ProcessingMinutes = proc, RequiresDeposit = deposit, DepositAmount = deposit ? Math.Round(price * 0.25m) : 0,
                Code = new string(name.Where(char.IsUpper).ToArray()), BufferMinutes = 0
            };
            foreach (var (p, q) in usage) s.ProductUsages.Add(new ServiceProductUsage { ServiceId = s.Id, ProductId = p.Id, Quantity = q });
            return s;
        }

        var svWomensCut = Svc(cats[0], "Signature Cut & Finish", 85, 60, 42, usage: new[] { (bbShampoo, 15m), (bbConditioner, 15m) });
        var svMensCut = Svc(cats[0], "Men's Cut & Style", 48, 45, 28, usage: new[] { (bbShampoo, 10m) });
        var svBlowDry = Svc(cats[0], "Blow-dry & Style", 45, 45, 7, usage: new[] { (bbShampoo, 15m), (bbConditioner, 10m) });
        var svUpdo = Svc(cats[0], "Occasion Up-do", 95, 60, 0, deposit: true);
        var svKids = Svc(cats[0], "Kids Cut (under 12)", 28, 30, 35);
        var svRoots = Svc(cats[1], "Root Colour", 95, 90, 35, 30, 35, false, (colourTube, 60m), (developer, 60m), (bbShampoo, 15m));
        var svFullColour = Svc(cats[1], "Full Head Colour", 140, 120, 42, 40, 40, false, (colourTube, 90m), (developer, 90m), (bbShampoo, 20m), (bbConditioner, 15m));
        var svBalayage = Svc(cats[1], "Balayage", 240, 180, 84, 60, 50, true, (lightener, 60m), (developer, 120m), (foils, 40m), (bondBuilder, 10m), (colourTube, 30m));
        var svToner = Svc(cats[1], "Gloss / Toner", 55, 45, 42, 15, 20, false, (colourTube, 30m), (developer, 30m));
        var svHighlights = Svc(cats[1], "Half-head Highlights", 165, 120, 56, 45, 35, false, (lightener, 40m), (developer, 80m), (foils, 60m));
        var svBond = Svc(cats[2], "Bond Repair Treatment", 45, 30, 28, usage: new[] { (bondBuilder, 15m) });
        var svKeratin = Svc(cats[2], "Keratin Smoothing", 280, 150, 120, 60, 30, true);
        var svScalp = Svc(cats[2], "Scalp Ritual", 55, 40, 28, usage: new[] { (massageOil, 10m) });
        var svFade = Svc(cats[3], "Skin Fade", 42, 45, 21);
        var svBeard = Svc(cats[3], "Beard Sculpt & Hot Towel", 32, 30, 14, usage: new[] { (shaveGel, 20m) });
        var svShave = Svc(cats[3], "Traditional Wet Shave", 45, 40, 14, usage: new[] { (shaveGel, 30m) });
        var svMassage = Svc(cats[4], "Aromatherapy Massage 60'", 110, 60, 28, usage: new[] { (massageOil, 40m) });
        var svFacial = Svc(cats[4], "Glow Facial", 95, 60, 35, usage: new[] { (facialMask, 25m) });
        var svGel = Svc(cats[5], "Gel Manicure", 48, 45, 21, usage: new[] { (gelPolish, 1.5m) });
        var svPedi = Svc(cats[5], "Spa Pedicure", 62, 60, 35, usage: new[] { (gelPolish, 1.5m), (massageOil, 10m) });
        var svBrows = Svc(cats[5], "Brow Shape & Tint", 35, 30, 28, usage: new[] { (waxPot, 12m) });
        var services = new[] { svWomensCut, svMensCut, svBlowDry, svUpdo, svKids, svRoots, svFullColour, svBalayage, svToner, svHighlights, svBond, svKeratin, svScalp, svFade, svBeard, svShave, svMassage, svFacial, svGel, svPedi, svBrows };
        svBond.IsAddOn = true;
        svToner.IsAddOn = true;
        db.Services.AddRange(services);

        // Who does what
        var skills = new Dictionary<Staff, Service[]>
        {
            [ava] = new[] { svWomensCut, svBlowDry, svUpdo, svFullColour, svBalayage, svToner, svKeratin, svBond },
            [marcus] = new[] { svWomensCut, svMensCut, svBlowDry, svRoots, svHighlights, svKids, svBond },
            [priya] = new[] { svRoots, svFullColour, svBalayage, svToner, svHighlights, svBond, svWomensCut },
            [jordan] = new[] { svMensCut, svFade, svBeard, svShave, svKids },
            [mia] = new[] { svWomensCut, svBlowDry, svMensCut, svKids, svToner, svRoots, svScalp },
            [elena] = new[] { svMassage, svFacial, svGel, svPedi, svBrows, svScalp },
            [leo] = new[] { svBlowDry, svScalp, svBond },
        };
        // Senior pricing for Ava
        db.StaffServiceOverrides.Add(new StaffServiceOverride { StaffId = ava.Id, ServiceId = svWomensCut.Id, Price = 110 });
        db.StaffServiceOverrides.Add(new StaffServiceOverride { StaffId = leo.Id, ServiceId = svBlowDry.Id, Price = 38, DurationMinutes = 50 });
        foreach (var sv in services.Where(sv => !skills[jordan].Contains(sv)))
            db.StaffServiceOverrides.Add(new StaffServiceOverride { StaffId = jordan.Id, ServiceId = sv.Id, CanPerform = false });
        foreach (var sv in services.Where(sv => !skills[elena].Contains(sv)))
            db.StaffServiceOverrides.Add(new StaffServiceOverride { StaffId = elena.Id, ServiceId = sv.Id, CanPerform = false });

        // ── Marketing ──
        var gold = new MembershipPlan { Name = "Aether Gold", Description = "10% off services, 5% off retail, monthly blow-dry, double points", Fee = 49, ServiceDiscountPercent = 0.10m, RetailDiscountPercent = 0.05m, IncludedServiceId = svBlowDry.Id, IncludedQuantityPerPeriod = 1, LoyaltyMultiplier = 2, Color = "#C9A24A" };
        var barberClub = new MembershipPlan { Name = "Barber Club", Description = "15% off barbering, priority booking", Fee = 29, ServiceDiscountPercent = 0.15m, LoyaltyMultiplier = 1.5m, Color = "#3FA38A" };
        db.MembershipPlans.AddRange(gold, barberClub);
        var blowPack = new Package { Name = "Blow-dry Bar ×5", Description = "Five blow-dries, valid 6 months", Price = 195, ValidityDays = 180 };
        blowPack.Items.Add(new PackageItem { PackageId = blowPack.Id, ServiceId = svBlowDry.Id, Quantity = 5 });
        var bridal = new Package { Name = "Bridal Glow", Description = "Trial + wedding-day up-do, facial and gel manicure", Price = 320, ValidityDays = 365 };
        bridal.Items.Add(new PackageItem { PackageId = bridal.Id, ServiceId = svUpdo.Id, Quantity = 2 });
        bridal.Items.Add(new PackageItem { PackageId = bridal.Id, ServiceId = svFacial.Id, Quantity = 1 });
        bridal.Items.Add(new PackageItem { PackageId = bridal.Id, ServiceId = svGel.Id, Quantity = 1 });
        var fadePack = new Package { Name = "Fresh Fade ×4", Description = "Four skin fades, valid 4 months", Price = 150, ValidityDays = 120 };
        fadePack.Items.Add(new PackageItem { PackageId = fadePack.Id, ServiceId = svFade.Id, Quantity = 4 });
        db.Packages.AddRange(blowPack, bridal, fadePack);
        db.Promotions.AddRange(
            new Promotion { Name = "Welcome 10%", Code = "WELCOME10", Type = DiscountType.Percentage, Value = 0.10m },
            new Promotion { Name = "Retail Week 20%", Code = "RETAIL20", Type = DiscountType.Percentage, Value = 0.20m, AppliesToServices = false, StartsOn = today.AddDays(-3), EndsOn = today.AddDays(10) },
            new Promotion { Name = "$15 off over $100", Code = "TREAT15", Type = DiscountType.Fixed, Value = 15, MinimumSpend = 100 });

        // ── Clients ──
        var first = new[] { "Olivia", "Emma", "Charlotte", "Amelia", "Isla", "Grace", "Chloe", "Zara", "Hannah", "Lucy", "Nina", "Freya", "Aisha", "Maya", "Ruby", "Leah", "Sienna", "Ella", "Noah", "Liam", "Ethan", "James", "Oscar", "Ravi", "Daniel", "Arjun", "Tom", "Sam", "Kai", "Max", "Julia", "Clara", "Imani", "Yuki", "Rosa", "Hugo", "Felix", "Theo", "Anya", "Bea" };
        var last = new[] { "Hughes", "Patel", "Wright", "Garcia", "Kim", "Okafor", "Silva", "Novak", "Murphy", "Rossi", "Ahmed", "Fischer", "Dubois", "Kowalski", "Tanaka", "Moreau", "Jensen", "Costa", "Walsh", "Singh" };
        var tags = new[] { "", "VIP", "Curly hair", "Sensitive scalp", "Prefers quiet", "Bride 2027", "Blonde journey", "", "", "Student" };
        var sources = new[] { "Instagram", "Walk-by", "Referral", "Google", "TikTok", "Gift card" };
        var males = new HashSet<string> { "Noah", "Liam", "Ethan", "James", "Oscar", "Ravi", "Daniel", "Arjun", "Tom", "Sam", "Kai", "Max", "Hugo", "Felix", "Theo" };
        var clients = new List<Client>();
        for (var i = 0; i < first.Length; i++)
        {
            var isMale = males.Contains(first[i]);
            var c = new Client
            {
                FirstName = first[i], LastName = last[i % last.Length], Phone = $"+1 555 7{i:000}", Email = $"{first[i].ToLower()}.{last[i % last.Length].ToLower()}@example.com",
                Gender = isMale ? Gender.Male : Gender.Female, Birthday = new DateTime(1975 + rnd.Next(30), rnd.Next(1, 13), rnd.Next(1, 28)),
                Tags = tags[rnd.Next(tags.Length)], ReferralSource = sources[rnd.Next(sources.Length)],
                PreferredStaffId = isMale ? (rnd.NextDouble() < 0.7 ? jordan.Id : marcus.Id) : new[] { ava, priya, mia, marcus, elena }[rnd.Next(5)].Id,
                PreferredChannel = rnd.NextDouble() < 0.6 ? MessageChannel.WhatsApp : MessageChannel.Sms,
                Allergies = i % 9 == 0 ? "PPD sensitivity — patch test 48h before colour" : i % 13 == 0 ? "Nut oils" : "",
                Preferences = i % 4 == 0 ? "Oat latte, no small talk before 10am" : i % 5 == 0 ? "Likes face-framing layers; hates heavy product" : "",
            };
            clients.Add(c);
        }
        // Birthday this week for a couple of clients
        clients[0].Birthday = new DateTime(1990, today.Month, Math.Min(today.Day + 1, 28));
        clients[5].Birthday = new DateTime(1987, today.Month, Math.Min(today.Day + 3, 28));
        var hh = new Household { Name = "Hughes family" };
        db.Households.Add(hh);
        clients[0].HouseholdId = hh.Id;
        clients[18].HouseholdId = hh.Id; // Noah Hughes
        db.Clients.AddRange(clients);

        db.ColorFormulas.Add(new ColorFormula
        {
            ClientId = clients[1].Id, StaffId = priya.Id, StaffName = priya.FullName, Date = today.AddDays(-35), Title = "Root touch-up",
            Developer = "20 vol 1:1", ProcessingMinutes = 35, Technique = "Root application, pull through last 5 min", Result = "Even coverage, slightly warm at temples",
            Components = { new ColorFormulaComponent { ProductId = colourTube.Id, Shade = "6.0", Amount = 40, Unit = "g" }, new ColorFormulaComponent { ProductId = colourTube.Id, Shade = "6.1", Amount = 20, Unit = "g" } }
        });
        db.ColorFormulas.Add(new ColorFormula
        {
            ClientId = clients[6].Id, StaffId = ava.Id, StaffName = ava.FullName, Date = today.AddDays(-80), Title = "Balayage + gloss",
            Developer = "Lightener 20 vol + bond builder", ProcessingMinutes = 45, Technique = "Hand-painted balayage, toned with 9.12 gloss", Result = "Bright, cool beige blonde",
            Components = { new ColorFormulaComponent { ProductId = lightener.Id, Shade = "Lightener", Amount = 60, Unit = "g" }, new ColorFormulaComponent { ProductId = colourTube.Id, Shade = "9.12", Amount = 30, Unit = "g" } }
        });
        db.ClientNotes.Add(new ClientNote { ClientId = clients[9].Id, StaffName = "Sofia Reyes", Text = "Running late often — book with 15 min buffer.", IsAlert = true, Date = today.AddDays(-20) });

        var goldMember = new ClientMembership { ClientId = clients[2].Id, MembershipPlanId = gold.Id, StartDate = today.AddMonths(-3), NextBillingDate = today.AddDays(9), CreditsRemaining = 1 };
        db.ClientMemberships.Add(goldMember);
        var cp = new ClientPackage { ClientId = clients[3].Id, PackageId = blowPack.Id, Name = blowPack.Name, PurchasedOn = today.AddDays(-30), ExpiresOn = today.AddDays(150), PricePaid = 195 };
        cp.Items.Add(new ClientPackageItem { ClientPackageId = cp.Id, ServiceId = svBlowDry.Id, ServiceName = svBlowDry.Name, QuantityTotal = 5, QuantityUsed = 2 });
        db.ClientPackages.Add(cp);
        var gc = new GiftCard { Code = "GC-DEMO-2026", InitialValue = 100, Balance = 60, IssuedOn = today.AddDays(-40), ExpiresOn = today.AddDays(325), RecipientName = "Ruby Murphy", PurchaserClientId = clients[13].Id };
        gc.Transactions.Add(new GiftCardTransaction { GiftCardId = gc.Id, Amount = 100, BalanceAfter = 100, Date = today.AddDays(-40), Note = "Issued" });
        gc.Transactions.Add(new GiftCardTransaction { GiftCardId = gc.Id, Amount = -40, BalanceAfter = 60, Date = today.AddDays(-12), Note = "Redeemed" });
        db.GiftCards.Add(gc);

        // ── History: 60 days of appointments and paid tickets ──
        var bookable = new[] { ava, marcus, priya, jordan, mia, elena, leo };
        var ticketSeq = new Dictionary<DateTime, int>();
        var ptd = new Dictionary<(Guid, TicketLineType, int), decimal>();
        var planById = new[] { senior, tiered, barberPlan, juniorPlan, deskPlan }.ToDictionary(p => p.Id);

        for (var dayOffset = -60; dayOffset <= 14; dayOffset++)
        {
            var day = today.AddDays(dayOffset);
            if (day.DayOfWeek == DayOfWeek.Sunday) continue;
            foreach (var st in bookable)
            {
                var hours = st.WorkingHours.First(h => h.Day == day.DayOfWeek);
                if (!hours.IsWorking) continue;
                var t = day + hours.Start;
                var end = day + hours.End;
                var busyness = dayOffset > 0 ? 0.45 - dayOffset * 0.02 : day.DayOfWeek is DayOfWeek.Friday or DayOfWeek.Saturday ? 0.85 : 0.65;
                while (t < end.AddMinutes(-30))
                {
                    var svc = skills[st][rnd.Next(skills[st].Length)];
                    var duration = svc.DurationMinutes;
                    if (t.AddMinutes(duration) > end) break;
                    if (rnd.NextDouble() > busyness) { t = t.AddMinutes(30); continue; }

                    var client = PickClient(rnd, clients, st, svc);
                    var walkIn = rnd.NextDouble() < 0.1;
                    var appt = new Appointment
                    {
                        BranchId = branch.Id, ClientId = client.Id, Start = t, End = t.AddMinutes(duration),
                        Source = walkIn ? AppointmentSource.WalkIn : rnd.NextDouble() < 0.3 ? AppointmentSource.Online : AppointmentSource.Phone,
                        BookedById = sofia.Id, CreatedAtUtc = t.AddDays(-rnd.Next(1, 20)).ToUniversalTime()
                    };
                    var price = svc == svWomensCut && st == ava ? 110 : svc == svBlowDry && st == leo ? 38 : svc.Price;
                    appt.Items.Add(new AppointmentItem
                    {
                        AppointmentId = appt.Id, ServiceId = svc.Id, StaffId = st.Id, Start = t, DurationMinutes = duration,
                        ProcessingOffsetMinutes = svc.ProcessingOffsetMinutes, ProcessingMinutes = svc.ProcessingMinutes, Price = price
                    });

                    var isPast = appt.End <= now;
                    var inProgress = appt.Start <= now && appt.End > now;
                    if (isPast)
                    {
                        var roll = rnd.NextDouble();
                        if (roll < 0.04) { appt.Status = AppointmentStatus.NoShow; client.NoShowCount++; }
                        else if (roll < 0.08) { appt.Status = AppointmentStatus.Cancelled; appt.CancellationReason = "Client rescheduled"; }
                        else
                        {
                            appt.Status = AppointmentStatus.Completed;
                            appt.CompletedAtUtc = appt.End.ToUniversalTime();
                            var ticket = BuildHistoricTicket(db, branch, appt, svc, st, client, price, retail, rnd, sofia, ticketSeq, ptd, planById, settings);
                            appt.TicketId = ticket.Id;
                        }
                    }
                    else if (inProgress)
                    {
                        appt.Status = AppointmentStatus.InService;
                        appt.CheckedInAtUtc = appt.Start.AddMinutes(-5).ToUniversalTime();
                        appt.StartedAtUtc = appt.Start.ToUniversalTime();
                    }
                    else if (day == today)
                    {
                        appt.Status = appt.Start < now.AddMinutes(45) ? AppointmentStatus.CheckedIn : rnd.NextDouble() < 0.6 ? AppointmentStatus.Confirmed : AppointmentStatus.Booked;
                    }
                    else
                    {
                        appt.Status = rnd.NextDouble() < 0.5 ? AppointmentStatus.Confirmed : AppointmentStatus.Booked;
                        if (svc.RequiresDeposit) { appt.DepositAmount = svc.DepositAmount; appt.DepositPaid = svc.DepositAmount; appt.DepositMethod = PaymentMethod.Card; }
                    }
                    db.Appointments.Add(appt);

                    // Leave a natural gap; stylists can double up during processing time.
                    t = t.AddMinutes(svc.ProcessingMinutes > 0 && rnd.NextDouble() < 0.3 ? svc.ProcessingOffsetMinutes + 5 : duration + (rnd.NextDouble() < 0.3 ? 15 : 0));
                    t = new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute / 15 * 15, 0);
                }
            }
        }

        // ── Waitlist & time clock for today ──
        db.Waitlist.Add(new WaitlistEntry { BranchId = branch.Id, Name = "Walk-in (Ben)", Phone = "+1 555 9001", ServiceId = svFade.Id, AddedAt = now.AddMinutes(-12) });
        db.Waitlist.Add(new WaitlistEntry { BranchId = branch.Id, ClientId = clients[7].Id, Name = clients[7].FullName, ServiceId = svBlowDry.Id, AddedAt = now.AddMinutes(-4), Notes = "Happy with anyone" });
        foreach (var st in staff.Where(s => s.WorkingHours.First(h => h.Day == today.DayOfWeek).IsWorking))
        {
            var start = today + st.WorkingHours.First(h => h.Day == today.DayOfWeek).Start;
            if (start < now) db.TimeClock.Add(new TimeClockEntry { BranchId = branch.Id, StaffId = st.Id, ClockInUtc = start.AddMinutes(-rnd.Next(0, 10)).ToUniversalTime() });
        }

        // ── Purchasing history ──
        var po = new PurchaseOrder { BranchId = branch.Id, Number = "PO-" + today.ToString("yy") + "-0001", SupplierId = barberCo.Id, Status = PurchaseOrderStatus.Sent, OrderDate = today.AddDays(-2), ExpectedDate = today.AddDays(1), CreatedById = marcus.Id, Notes = "Beard oil running low" };
        po.Lines.Add(new PurchaseOrderLine { PurchaseOrderId = po.Id, ProductId = retail[7].Id, QuantityOrdered = 12, UnitCost = 5 });
        po.Lines.Add(new PurchaseOrderLine { PurchaseOrderId = po.Id, ProductId = shaveGel.Id, QuantityOrdered = 4, UnitCost = 16 });
        db.PurchaseOrders.Add(po);
        var grn = new GoodsReceivedNote { BranchId = branch.Id, Number = "GRN-" + today.ToString("yy") + "-0001", SupplierId = luxe.Id, Status = GrnStatus.Posted, ReceivedDate = today.AddDays(-14), SupplierInvoiceNumber = "LX-88231", ReceivedById = marcus.Id, PostedAtUtc = today.AddDays(-14).ToUniversalTime() };
        grn.Lines.Add(new GrnLine { GoodsReceivedNoteId = grn.Id, ProductId = colourTube.Id, QuantityReceived = 24, UnitCost = 7.2m, BatchNumber = "B2611" });
        grn.Lines.Add(new GrnLine { GoodsReceivedNoteId = grn.Id, ProductId = retail[0].Id, QuantityReceived = 12, UnitCost = 9.5m });
        db.GoodsReceivedNotes.Add(grn);

        db.Expenses.AddRange(
            new Expense { BranchId = branch.Id, Date = today.AddDays(-1), Category = "Supplies", Description = "Coffee & milk", Amount = 23.40m, PaidWith = PaymentMethod.Cash },
            new Expense { BranchId = branch.Id, Date = today.AddDays(-7), Category = "Laundry", Description = "Towel service", Amount = 86, PaidWith = PaymentMethod.Card },
            new Expense { BranchId = branch.Id, Date = today.AddDays(-20), Category = "Marketing", Description = "Instagram ads", Amount = 150, PaidWith = PaymentMethod.Card },
            new Expense { BranchId = branch.Id, Date = today.AddDays(-30), Category = "Rent", Description = "Monthly rent", Amount = 3200, PaidWith = PaymentMethod.BankTransfer });

        await db.SaveChangesAsync(ct);
        db.JournalChanges = true;
    }

    private static Client PickClient(Random rnd, List<Client> clients, Staff st, Service svc)
    {
        var loyal = clients.Where(c => c.PreferredStaffId == st.Id).ToList();
        return loyal.Count > 0 && rnd.NextDouble() < 0.75 ? loyal[rnd.Next(loyal.Count)] : clients[rnd.Next(clients.Count)];
    }

    private static Ticket BuildHistoricTicket(AppDbContext db, Branch branch, Appointment appt, Service svc, Staff st, Client client, decimal price,
        List<Product> retail, Random rnd, Staff cashier, Dictionary<DateTime, int> seq, Dictionary<(Guid, TicketLineType, int), decimal> ptd,
        Dictionary<Guid, CommissionPlan> plans, BusinessSettings settings)
    {
        var closedAt = appt.End.AddMinutes(rnd.Next(2, 9));
        var n = seq[closedAt.Date] = seq.GetValueOrDefault(closedAt.Date) + 1;
        var t = new Ticket
        {
            BranchId = branch.Id, Number = $"{closedAt:yyMMdd}-{n:000}", ClientId = client.Id, AppointmentId = appt.Id, CashierId = cashier.Id,
            OpenedAt = closedAt.AddMinutes(-2), ClosedAt = closedAt, Status = TicketStatus.Paid
        };
        t.Lines.Add(new TicketLine { TicketId = t.Id, Type = TicketLineType.Service, ItemId = svc.Id, Description = svc.Name, StaffId = st.Id, StaffName = st.FullName, UnitPrice = price, TaxRate = svc.TaxRate, Quantity = 1 });
        if (rnd.NextDouble() < 0.3)
        {
            var p = retail[rnd.Next(retail.Count)];
            t.Lines.Add(new TicketLine { TicketId = t.Id, Type = TicketLineType.Product, ItemId = p.Id, Description = p.Name, Category = p.Brand, StaffId = st.Id, StaffName = st.FullName, UnitPrice = p.RetailPrice, TaxRate = p.TaxRate, Quantity = 1, SortOrder = 1, Cost = p.CostPrice });
            db.StockMovements.Add(new StockMovement { BranchId = branch.Id, ProductId = p.Id, Type = StockMovementType.Sale, Quantity = -1, UnitCost = p.CostPrice, Date = closedAt, Reference = t.Number, TicketId = t.Id, Reason = "Sold" });
        }
        if (rnd.NextDouble() < 0.06) { t.DiscountType = DiscountType.Percentage; t.DiscountValue = 0.10m; t.DiscountReason = "Welcome 10%"; }

        TicketCalculator.Recalculate(t);
        t.TipTotal = rnd.NextDouble() < 0.55 ? Money.Round(t.Lines[0].NetExTax * new[] { 0.1m, 0.15m, 0.2m }[rnd.Next(3)]) : 0;
        TicketCalculator.Recalculate(t);

        // Backbar usage
        foreach (var u in svc.ProductUsages)
        {
            db.StockMovements.Add(new StockMovement { BranchId = branch.Id, ProductId = u.ProductId, Type = StockMovementType.ServiceUsage, Quantity = -u.Quantity, Date = closedAt, Reference = t.Number, TicketId = t.Id, Reason = svc.Name });
        }

        var method = rnd.NextDouble() switch { < 0.55 => PaymentMethod.Card, < 0.8 => PaymentMethod.Cash, < 0.95 => PaymentMethod.MobileWallet, _ => PaymentMethod.BankTransfer };
        t.Payments.Add(new Payment { TicketId = t.Id, Method = method, Amount = t.Total, Tendered = t.Total, PaidAt = closedAt, TakenById = cashier.Id });
        TicketCalculator.Recalculate(t);

        // Commission + tips
        if (st.CommissionPlanId is { } planId && plans.TryGetValue(planId, out var plan))
        {
            foreach (var line in t.Lines)
            {
                var key = (st.Id, line.Type, closedAt.Year * 100 + closedAt.Month);
                var prior = ptd.GetValueOrDefault(key);
                var r = CommissionCalculator.Calculate(plan, new CommissionLineInput(line.Type, line.ItemId, svc.CategoryId, line.Category, line.Quantity, line.NetExTax, 0, false, line.UnitPrice), prior);
                ptd[key] = prior + r.Basis;
                line.CommissionAmount = r.Amount;
                db.CommissionEntries.Add(new CommissionEntry { BranchId = branch.Id, StaffId = st.Id, TicketId = t.Id, TicketLineId = line.Id, Date = closedAt, LineType = line.Type, Description = $"{line.Description} · {r.RuleDescription}", Basis = r.Basis, Rate = r.Rate, Amount = r.Amount });
            }
        }
        foreach (var share in TipDistributor.Distribute(t.TipTotal, t.Lines, settings.TipMode, settings.TipPoolPercent))
            db.TipAllocations.Add(new TipAllocation { BranchId = branch.Id, TicketId = t.Id, StaffId = share.StaffId, Amount = share.Amount, Date = closedAt });

        // Loyalty & stats
        var points = LoyaltyCalculator.PointsEarned(t.Lines.Sum(l => l.NetExTax), settings.LoyaltyPointsPerCurrencyUnit);
        client.LoyaltyPoints += points;
        t.LoyaltyPointsEarned = points;
        client.VisitCount++;
        client.LifetimeSpend += t.Total - t.TipTotal;
        client.FirstVisit = client.FirstVisit is null || closedAt < client.FirstVisit ? closedAt : client.FirstVisit;
        client.LastVisit = client.LastVisit is null || closedAt > client.LastVisit ? closedAt : client.LastVisit;
        db.Tickets.Add(t);
        return t;
    }
}
