using System.Text.Json;
using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;

var currencyMode = args.Length == 3 && args[0] == "--currencies";
var keyMode = args.Length == 3 && args[0] == "--key-items";
var equipmentMode = args.Length == 3 && args[0] == "--equipment";
var causeCandidates = args.Length == 3 && args[0] == "--cause-candidates";
var moneyCandidates = args.Length == 3 && args[0] == "--money-candidates";
var marketCandidates = args.Length == 3 && args[0] == "--market-candidates";
var personalMode = args.Length == 3 && args[0] == "--personal";
var dresserMode = args.Length == 3 && args[0] == "--dresser-contracts";
var recipeMode = args.Length == 3 && args[0] == "--craft-recipes";
var shopMode = args.Length == 3 && args[0] == "--shops";
var serviceMode = args.Length == 3 && args[0] == "--services";
var openMode = args.Length == 3 && args[0] == "--opened";
var mode = openMode || shopMode || serviceMode || currencyMode || keyMode || equipmentMode || causeCandidates || moneyCandidates || marketCandidates || personalMode || dresserMode || recipeMode;
if (!mode && args.Length != 2) throw new ArgumentException("Usage: GameDataChecks [--currencies|--key-items|--equipment|--cause-candidates|--money-candidates|--market-candidates|--personal|--dresser-contracts|--craft-recipes] <KR sqpack directory> <result JSON path>. Static files only.");
var inputPath = args[mode ? 1 : 0];
var outputPath = args[mode ? 2 : 1];
using var game = new GameData(Path.GetFullPath(inputPath), new LuminaOptions { DefaultExcelLanguage = Language.Korean });
if (openMode)
{
    var names = game.GetExcelSheet<Item>()!; var opened = DuckbillLedger.Plugin.Capture.ShopSheets.Openable(names, game.GetExcelSheet<Lumina.Excel.RawRow>(name: DuckbillLedger.Plugin.Capture.ShopSheets.Appraisers)!); string Name(uint id) => names.TryGetRow(id, out var item) ? item.Name.ExtractText() : "";
    Openable[] Ways(uint id) => opened.TryGetValue(id, out var ways) ? [.. ways] : []; var all = opened.SelectMany(row => row.Value.Select(way => (Item: row.Key, Way: way))).ToArray();
    // Known lines: the two lockboxes of the first appraiser, the two of the Bozjan southern front, three counts of one item, the voucher of the company, and the cards of the Gold Saucer.
    var right = Ways(17341) is [{ By: OpenedBy.Appraiser, Count: 1 }] && Ways(17342) is [{ By: OpenedBy.Appraiser, Count: 40 }] && Ways(31357) is [{ By: OpenedBy.Appraiser, Count: 1 }] && Ways(33797) is [{ By: OpenedBy.Appraiser }] && Ways(21803).Select(way => way.Count).Order().SequenceEqual([1L, 10L, 50L]) &&
        Ways(43564) is [{ By: OpenedBy.Bag, Pays: true, Amount: 10000 }] && Ways(10131) is [{ Pays: true, Amount: 100 }] && Ways(14971) is [{ Amount: 30000 }] && Ways(16784) is [{ Amount: 50000 }] && Ways(22522) is [{ Amount: 5000 }];
    var text = JsonSerializer.Serialize(new { Items = opened.Count, Bag = all.Count(row => row.Way.By == OpenedBy.Bag), Paying = all.Count(row => row.Way.Pays), Appraiser = all.Count(row => row.Way.By == OpenedBy.Appraiser), MissingNames = opened.Keys.Count(id => Name(id).Length == 0), Known = right,
        Examples = all.OrderBy(row => row.Item).Where((_, i) => i % Math.Max(1, all.Length / 40) == 0).Select(row => $"{row.Item} {Name(row.Item)} x{row.Way.Count} {row.Way.By}{(row.Way.Pays ? " pays " + row.Way.Amount : "")}").ToArray() }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!); await File.WriteAllTextAsync(destination, text); Console.WriteLine(text);
    // The two items of the user's picture, a firework, and every food and medicine of the game.
    var uses = names.Where(row => row.RowId > 19 && !row.Name.IsEmpty && row.ItemAction.RowId != 0).Select(row => (Row: row, Way: DuckbillLedger.Plugin.Capture.ShopSheets.Use(row))).ToArray(); UseWay Used(uint id) => uses.Single(row => row.Row.RowId == id).Way;
    var meals = uses.Where(row => row.Row.ItemAction.Value.Action.RowId is 844 or 845 or 846).ToArray(); var silent = uses.Where(row => !row.Way.Shows && !opened.ContainsKey(row.Row.RowId)).ToArray();
    Console.WriteLine($"Uses {uses.Length}, effect {uses.Count(row => row.Way.Effect != 0)}, cast {uses.Count(row => row.Way.Cast > 0)}, timer {uses.Count(row => row.Way.Recast > 0)}, without a sign {silent.Length}: " + string.Join(", ", silent.GroupBy(row => row.Row.ItemUICategory.Value.Name.ExtractText()).OrderByDescending(group => group.Count()).Take(12).Select(group => $"{group.Key} {group.Count()}")));
    Console.WriteLine($"Meals {meals.Length}, without an effect {meals.Count(row => row.Way.Effect == 0)}, other strength in high quality {meals.Count(row => row.Way.Strength != row.Way.BetterStrength)}");
    if (Used(49240) is not { Effect: UseWay.Food, Strength: 702, Cast: 0, Recast: 0 } || Used(8214) is not { Effect: 0, Cast: 3, Recast: 10 } || Used(12042) is not { Cast: 0, Recast: 6 } || meals.Any(row => row.Way.Effect == 0)) throw new InvalidDataException("How items show their use needs review.");
    if (!right || all.Count(row => row.Way.By == OpenedBy.Bag) < 700) throw new InvalidDataException("The items that are opened need review.");
    return;
}
if (serviceMode)
{
    var people = game.GetExcelSheet<ENpcBase>()!; var names = game.GetExcelSheet<ENpcResident>()!; var ways = game.GetExcelSheet<Warp>()!; var stands = game.GetExcelSheet<ChocoboTaxiStand>()!; var grades = game.GetExcelSheet<MateriaGrade>()!; var matches = game.GetExcelSheet<TripleTriad>()!; var talks = game.GetExcelSheet<CustomTalk>()!;
    string Name(uint id) => names.TryGetRow(id, out var row) ? row.Singular.ExtractText() : "";
    ServicePrice[] Of(uint id) => [.. DuckbillLedger.Plugin.Capture.ServiceSheets.Read(id, people, ways, stands, grades, matches, talks)];
    var all = people.Select(row => (Id: row.RowId, Prices: Of(row.RowId))).Where(row => row.Prices.Length > 0).ToArray();
    // The captain with three ways of 40, the airship counter of one town, a porter who also sells a way, a melder, and the seller of the daily lottery.
    var right = Of(1003584) is { Length: 3 } captain && captain.All(price => price is { Cause: FlowCause.PaidTravel, Amount: 40, Territory: > 0 }) && Of(1000106).Contains(new(FlowCause.PaidTravel, 120, 130)) && Of(1000106).Contains(new(FlowCause.PaidTravel, 300, 963)) &&
        Of(1000136) is var both && both.Contains(new(FlowCause.PaidTravel, 80, 148)) && both.Contains(new(FlowCause.ChocoboPorter, 30)) && Of(1017619) is { Length: 12 } melder && melder.Contains(new(FlowCause.MeldFee, 2000)) && Of(1010445) is [{ Cause: FlowCause.LotteryTicket, Amount: 10 }] && Of(1001425).Length == 0 &&
        Of(1010446) is [{ Cause: FlowCause.WeeklyLottery, Amount: 0 }] && ServicePrices.Lottery(Of(1010451)) == FlowCause.WeeklyLottery && ServicePrices.Lottery(Of(1010445)) == FlowCause.LotteryTicket && ServicePrices.SellsPoints(Of(1011038)) && all.Count(row => ServicePrices.Lottery(row.Prices) is not null) == 3 && all.Count(row => ServicePrices.SellsPoints(row.Prices)) == 1 &&
        // The fortune teller of the new year names the price in the talk. Every person with such a price has only that one.
        Of(1042654) is [{ Cause: FlowCause.EventFee, Amount: 100, Territory: 0 }] && all.Where(row => row.Prices.Any(price => price.Cause == FlowCause.EventFee)).All(row => row.Prices.Length == 1);
    var unclear = all.Where(row => row.Prices.GroupBy(price => (ServicePrices.Asset(price.Cause), price.Amount)).Any(group => group.Select(price => price.Cause).Distinct().Count() > 1)).Select(row => $"{row.Id} {Name(row.Id)}").ToArray();
    var text = JsonSerializer.Serialize(new { People = all.Length, ByService = all.SelectMany(row => row.Prices.Select(price => price.Cause).Distinct()).GroupBy(cause => cause).ToDictionary(group => group.Key.ToString(), group => group.Count()), Known = right, SamePriceForTwoServices = unclear,
        Examples = all.Where((_, i) => i % Math.Max(1, all.Length / 20) == 0).Select(row => $"{row.Id} {Name(row.Id)}: {string.Join(", ", row.Prices.Select(price => $"{price.Cause} {price.Amount}{(price.Territory > 0 ? " > " + price.Territory : "")}"))}").ToArray() }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!); await File.WriteAllTextAsync(destination, text); Console.WriteLine(text);
    if (!right || all.Length < 200) throw new InvalidDataException("The prices of people need review.");
    return;
}
if (shopMode)
{
    var offers = DuckbillLedger.Plugin.Capture.ShopSheets.Read(game.GetExcelSheet<TomestonesItem>()!, game.GetExcelSheet<SpecialShop>()!, game.GetExcelSheet<GCScripShopCategory>()!, game.GetSubrowExcelSheet<GCScripShopItem>()!, game.GetExcelSheet<Item>()!, game.GetExcelSheet<TripleTriadCardResident>()!);
    // The card that the user sold on 2027-01-02, and nothing else in the index under the points.
    var cards = offers.TryGetValue(new(AssetNamespace.Item, ShopOffers.CardPoints), out var sold) ? sold : []; var ifrit = cards.Any(row => row is { Shop: ShopOffers.CardCounter, Costs: [{ Asset.Id: 9811, Count: 1 }], Received: [{ Count: 500 }] });
    var lines = offers.Values.SelectMany(rows => rows).ToArray(); var names = game.GetExcelSheet<Item>()!; string Name(uint id) => names.TryGetRow(id, out var item) ? item.Name.ExtractText() : "";
    string Side(ImmutableArray<TradePart> parts) => string.Join(" + ", parts.Select(part => $"{Name(part.Asset.Id)}{(part.Asset.IsHq ? " HQ" : "")} {part.Count}"));
    var paidWith = lines.SelectMany(row => row.Costs).Where(part => ItemNotice.IsWallet(part.Asset)).GroupBy(part => part.Asset.Id).OrderBy(group => group.Key).Select(group => new { Id = group.Key, Name = Name(group.Key), Lines = group.Count() }).ToArray();
    // The purchase in the user's screenshot of 2026-12-31: 950 of the tomestone 48 for this book.
    var book = offers.TryGetValue(new(AssetNamespace.Item, 52581), out var known) && known.Any(row => row.Costs is [{ Asset.Id: 48, Count: 950 }] && row.Received is [{ Count: 1 }]);
    var report115 = JsonSerializer.Serialize(new { Items = offers.Count, Lines = lines.Length, MissingNames = lines.SelectMany(row => row.Costs.Concat(row.Received)).Count(part => Name(part.Asset.Id).Length == 0), PaidWith = paidWith, KnownPurchase = book, Cards = cards.Length, KnownCard = ifrit,
        Examples = lines.Where((_, i) => i % Math.Max(1, lines.Length / 12) == 0).Select(row => $"{row.Shop}: {Side(row.Costs)} > {Side(row.Received)}").ToArray() }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!); await File.WriteAllTextAsync(destination, report115); Console.WriteLine(report115);
    var scrips = KeptCurrencyContracts.Special.Where(id => id is 33913 or 33914 or 41784 or 41785).All(id => paidWith.Any(row => row.Id == id));
    if (!book || !ifrit || cards.Length < 400 || cards.Any(row => row.Shop != ShopOffers.CardCounter) || !scrips || paidWith.Length < 30) throw new InvalidDataException("The price tables of the shops need review.");
    return;
}
if (recipeMode)
{
    var rows = game.GetExcelSheet<Recipe>()!.Where(row => row.RowId > 0 && row.ItemResult.RowId > 1).Select(row =>
        new CraftRecipeEvidence(row.RowId, row.ItemResult.RowId, row.AmountResult,
            row.Ingredient.Select((item, index) => new CraftIngredient(item.RowId, row.AmountIngredient[index]))
                .Where(value => value.Amount != 0).ToImmutableArray())).ToImmutableArray();
    var unique = rows.GroupBy(row => row.Result).Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    var named = game.GetExcelSheet<Item>()!.Where(row => row.RowId > 1 && !row.Name.IsEmpty).Select(row => row.RowId).ToImmutableHashSet();
    var eligible = CraftRecipeCatalog.Select(rows, named);
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(new { Recipes = rows.Length, UniqueResults = unique.Length, EligibleUniqueResults = eligible.Count, MaximumIngredients = rows.Max(row => row.Ingredients.Length),
        EmptyIngredients = rows.Count(row => row.Ingredients.Length == 0), SelfInputs = rows.Count(row => row.Ingredients.Any(value => value.Item == row.Result)),
        DuplicateInputs = rows.Count(row => row.Ingredients.Select(value => value.Item).Distinct().Count() != row.Ingredients.Length), Examples = unique.Take(3).ToArray() }));
    return;
}
if (dresserMode)
{
    var items = game.GetExcelSheet<Item>()!;
    var rows = game.GetExcelSheet<MirageStoreSetItem>()!.Select(row => new
    {
        Set = row.RowId,
        Name = items.TryGetRow(row.RowId, out var item) ? item.Name.ExtractText() : "",
        Equip = items.TryGetRow(row.RowId, out item) ? item.EquipSlotCategory.RowId : 0,
        Pieces = new uint[] { row.MainHand.RowId, row.OffHand.RowId, row.Head.RowId, row.Body.RowId, row.Hands.RowId, row.Legs.RowId,
            row.Feet.RowId, row.Earrings.RowId, row.Necklace.RowId, row.Bracelets.RowId, row.Ring.RowId },
    }).Where(row => row.Set > 1 && row.Pieces.Any(id => id != 0)).ToArray();
    var gear = items.Where(row => row.EquipSlotCategory.RowId != 0).Select(row => row.RowId).ToImmutableHashSet();
    var dresserContract = new DresserReadbackContract(gear, rows.ToImmutableDictionary(row => row.Set, row => row.Pieces.ToImmutableArray()));
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(new { Valid = dresserContract.IsValid, GearItems = gear.Count, Sets = rows.Length, PieceReferences = rows.Sum(row => row.Pieces.Count(id => id != 0)),
        MissingItems = rows.SelectMany(row => row.Pieces).Where(id => id != 0 && !items.TryGetRow(id, out _)).Distinct().ToArray(), Examples = rows.Take(5).ToArray() }));
    if (!dresserContract.IsValid) throw new InvalidDataException("Dresser set/gear catalog needs review.");
    return;
}
if (moneyCandidates || marketCandidates)
{
    string[] terms = marketCandidates ? ["장터", "시장", "출품", "매물", "수수료", "집사", "팔렸", "판매"] : ["길", "무작위", "보상", "공략", "전리품", "소지금"];
    var rows = game.GetExcelSheet<LogMessage>()!.Select(row => new { Id = row.RowId, Text = row.Text.ExtractText(), Macro = row.Text.ToMacroString() })
        .Where(row => terms.Any(term => row.Text.Contains(term, StringComparison.Ordinal))).ToArray();
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Static money candidates: {rows.Length}; {destination}"); return;
}
if (causeCandidates)
{
    string[] terms = ["제작", "만들었", "분해", "정제", "버렸", "납품", "교환", "발송", "우편", "팔렸", "판매", "소재", "분실",
        "건넸", "지불", "제공", "전달", "반납", "지급", "수리", "장착", "염색", "금단"];
    var rows = game.GetExcelSheet<LogMessage>()!.Select(row => new { Id = row.RowId, Text = row.Text.ExtractText(), Macro = row.Text.ToMacroString() })
        .Where(row => row.Id is >= 1150 and <= 1177 or >= 3548 and <= 3565 or >= 4321 and <= 4324 || terms.Any(term => row.Text.Contains(term, StringComparison.Ordinal))).ToArray();
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Static cause candidates: {rows.Length}; {destination}"); return;
}
if (personalMode)
{
    var cabinetSheet = game.GetExcelSheet<Cabinet>() ?? throw new InvalidDataException("Cabinet sheet unavailable.");
    var rows = cabinetSheet.Where(row => row.Item.RowId != 0).Select(row => new { Cabinet = row.RowId, Item = row.Item.RowId }).ToArray();
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    var itemSheet = game.GetExcelSheet<Item>()!;
    var invalid = rows.Where(row => !itemSheet.TryGetRow(row.Item, out _)).ToArray();
    var nonEquipment = rows.Where(row => itemSheet.TryGetRow(row.Item, out var item) && item.EquipSlotCategory.RowId == 0)
        .Select(row => new { row.Cabinet, row.Item, Name = itemSheet.GetRow(row.Item).Name.ExtractText() }).ToArray();
    var cabinetContract = new CabinetReadbackContract(rows.Select(row => new CabinetCatalogItem(row.Cabinet, row.Item)).ToImmutableArray());
    Console.WriteLine(JsonSerializer.Serialize(new { CabinetRows = rows.Length, DistinctItems = rows.Select(row => row.Item).Distinct().Count(), HighestRow = rows.Max(row => row.Cabinet), Valid = cabinetContract.IsValid, InvalidItems = invalid, NonEquipment = nonEquipment, Destination = destination }));
    if (!cabinetContract.IsValid || invalid.Length != 0) throw new InvalidDataException("Cabinet catalog contract needs review.");
    return;
}
if (equipmentMode)
{
    var items = game.GetExcelSheet<Item>() ?? throw new InvalidDataException("Equipment Item sheet unavailable.");
    var gear = items.Where(row => row.EquipSlotCategory.RowId != 0).Select(row => row.RowId).ToImmutableHashSet();
    var materiaGear = items.Where(row => row.EquipSlotCategory.RowId != 0 && row.MateriaSlotCount > 0).Select(row => row.RowId).ToImmutableHashSet();
    var dyeChannels = items.Where(row => row.EquipSlotCategory.RowId != 0 && row.DyeCount is 1 or 2).ToImmutableDictionary(row => row.RowId, row => row.DyeCount);
    var materia = (game.GetExcelSheet<Materia>() ?? throw new InvalidDataException("Materia sheet unavailable."))
        .Where(row => row.RowId is > 0 and <= ushort.MaxValue).ToImmutableDictionary(row => (ushort)row.RowId,
            row => row.Item.Select((item, grade) => (item.RowId, Grade: grade)).Where(pair => pair.RowId != 0 && pair.Grade <= byte.MaxValue)
                .Select(pair => (byte)pair.Grade).ToImmutableHashSet());
    var stains = (game.GetExcelSheet<Stain>() ?? throw new InvalidDataException("Stain sheet unavailable."))
        .Where(row => row.RowId is > 0 and <= byte.MaxValue).Select(row => (byte)row.RowId).ToImmutableHashSet();
    var materiaItems = game.GetExcelSheet<Materia>()!.Where(row => row.RowId is > 0 and <= ushort.MaxValue)
        .SelectMany(row => row.Item.Select((item, grade) => (Type: (ushort)row.RowId, Grade: grade, Item: item.RowId)))
        .Where(pair => pair.Item != 0 && pair.Grade <= byte.MaxValue).ToImmutableDictionary(pair => (pair.Type, (byte)pair.Grade), pair => pair.Item);
    var stainNames = game.GetExcelSheet<Stain>()!.Where(row => row.RowId is > 0 and <= byte.MaxValue).ToImmutableDictionary(row => (byte)row.RowId, row => row.Name.ExtractText());
    // Research comparison only: these date-storage IDs come from the installed public SDK
    // wrapper's managed IsMateriaUsedForDate getter. They are never a product ID whitelist.
    uint[] dateIds = [8575, 8693, 8694, 8695, 8696, 8698, 8699, 9560];
    var overlap = dateIds.Where(materiaGear.Contains).ToArray();
    var contract = new EquipmentReadbackContract(gear, materia, stains, materiaGear, dyeChannels, materiaItems, stainNames);
    var example = materiaGear.Order().First();
    var dyeCount = dyeChannels.GetValueOrDefault(example);
    var validZero = EquipmentAttributeAdmission.Accept(new(DuckbillLedger.Core.AssetNamespace.Item, example), new([0, 0, 0, 0, 0], [0, 0, 0, 0, 0],
        dyeCount is 1 or 2 ? Enumerable.Repeat((byte)0, dyeCount).ToImmutableArray() : default, 0), contract);
    var version = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inputPath))!, "ffxivgame.ver");
    var jsonEquipment = JsonSerializer.Serialize(new { GameVersion = File.ReadAllText(version).Trim(), Language = "Korean", GearItems = gear.Count,
        MateriaTypes = materia.Count, SupportedMateriaGrades = materia.Sum(pair => pair.Value.Count), StainIds = stains.Count, MateriaEligibleGear = materiaGear.Count,
        DyeEligibleGear = dyeChannels.Count, DateStorageIdsOverlappingMateriaEligibleGear = overlap, KnownZeroAccepted = validZero,
        DecodedMateriaPairs = materiaItems.Count, NamedMateriaPairs = materiaItems.Count(pair => items.TryGetRow(pair.Value, out var item) && !item.Name.IsEmpty),
        NamedStains = stainNames.Count(pair => !string.IsNullOrWhiteSpace(pair.Value)),
        MateriaNameExamples = materiaItems.Take(3).Select(pair => new { Type = pair.Key.Type, Grade = pair.Key.Item2, Item = pair.Value,
            Name = items.TryGetRow(pair.Value, out var item) ? item.Name.ExtractText() : "" }).ToArray(),
        Scope = "Static sheet shapes/eligibility only; not native reads, ownership, observed attributes or lifetime validation" }, new JsonSerializerOptions { WriteIndented = true });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, jsonEquipment); Console.WriteLine(jsonEquipment);
    if (!validZero || overlap.Length != 0 || gear.IsEmpty || materia.IsEmpty || stains.IsEmpty) throw new InvalidDataException("Equipment attribute eligibility needs review.");
    return;
}
if (keyMode)
{
    var events = game.GetExcelSheet<EventItem>() ?? throw new InvalidDataException("EventItem sheet unavailable.");
    var examples = events.Where(e => !e.Name.IsEmpty).Take(5).Select(e => new { e.RowId, Name = e.Name.ExtractText() }).ToArray();
    var version = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inputPath))!, "ffxivgame.ver");
    var jsonKey = JsonSerializer.Serialize(new { GameVersion = File.ReadAllText(version).Trim(), Language = "Korean", Rows = events.Count, Examples = examples }, new JsonSerializerOptions { WriteIndented = true });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, jsonKey); Console.WriteLine(jsonKey);
    if (examples.Length != 5 || examples.Any(e => e.RowId < 2_000_000)) throw new InvalidDataException("EventItem identity needs review.");
    return;
}
if (currencyMode)
{
    var items = game.GetExcelSheet<Item>() ?? throw new InvalidDataException("Item sheet unavailable.");
    var tomes = (game.GetExcelSheet<TomestonesItem>() ?? throw new InvalidDataException("TomestonesItem sheet unavailable.")).Where(t => t.Item.RowId != 0 && t.Tomestones.RowId != 0)
        .Select(t => new { t.RowId, Item = t.Item.RowId, Tomestone = t.Tomestones.RowId, Slot = t.CurrencyInventorySlot,
            Name = items.TryGetRow(t.Item.RowId, out var row) ? row.Name.ExtractText() : "",
            Category = items.TryGetRow(t.Item.RowId, out row) ? row.ItemUICategory.RowId : 0,
            Search = items.TryGetRow(t.Item.RowId, out row) ? row.ItemSearchCategory.RowId : 0,
            Equip = items.TryGetRow(t.Item.RowId, out row) ? row.EquipSlotCategory.RowId : 0 }).ToArray();
    var tomestoneSlots = TomestoneReadback.Select(tomes.Select(t => new TomestoneSheetRow(t.Item, t.Tomestone, t.Slot)).ToImmutableArray());
    var currencies = CharacterCurrencyContracts.All.Select(c => new { c.ItemId, Getter = c.Getter.ToString(), c.Company,
        Name = items.TryGetRow(c.ItemId, out var row) ? row.Name.ExtractText() : "",
        Valid = items.TryGetRow(c.ItemId, out row) && CharacterCurrencyContracts.ValidSheetRow(row.RowId, row.ItemUICategory.RowId,
            row.ItemSearchCategory.RowId, row.EquipSlotCategory.RowId, row.Name.ExtractText()) && (c.Getter != CurrencyGetter.Tomestones || tomestoneSlots.ContainsKey(c.ItemId)) }).ToArray();
    var kept = KeptCurrencyContracts.All.Select(id => new { ItemId = id, Name = items.TryGetRow(id, out var row) ? row.Name.ExtractText() : "", Valid = items.TryGetRow(id, out row) && KeptCurrencyContracts.ValidSheetRow(id, row.ItemUICategory.RowId, row.ItemSearchCategory.RowId, row.EquipSlotCategory.RowId, row.Name.ExtractText()) }).ToArray();
    // Every named currency of the game is either read or one of the old scrips.
    var missed = items.Where(row => row.ItemUICategory.RowId == 100 && row.Name.ExtractText().Length > 0 && !CharacterCurrencyProjector.IsWallet(row.RowId)).Select(row => new { row.RowId, Name = row.Name.ExtractText() }).ToArray();
    var companies = (game.GetExcelSheet<GrandCompany>() ?? throw new InvalidDataException("GrandCompany sheet unavailable.")).Where(c => c.RowId is >= 1 and <= 3).Select(c => new { c.RowId, Name = c.Name.ExtractText() }).ToArray();
    var currencyVersion = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inputPath))!, "ffxivgame.ver");
    var jsonCurrency = JsonSerializer.Serialize(new { GameVersion = File.ReadAllText(currencyVersion).Trim(), Language = "Korean", Currencies = currencies, Kept = kept, Missed = missed, Tomestones = tomes, Companies = companies }, new JsonSerializerOptions { WriteIndented = true });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, jsonCurrency); Console.WriteLine(jsonCurrency);
    if (currencies.Any(c => !c.Valid) || kept.Any(c => !c.Valid) || missed.Any(row => row.RowId is not (10308 or 10309 or 10310 or 10311 or 17833 or 17834))) throw new InvalidDataException("Supported currency sheet contract changed.");
    return;
}
var sheet = game.GetExcelSheet<LogMessage>() ?? throw new InvalidDataException("LogMessage sheet unavailable.");
var contracts = CauseLogContracts.Expected.Keys.Order().Select(id => new
{
    Id = id,
    Valid = sheet.TryGetRow(id, out var row) && CauseLogContracts.Validate(id, row.Text.ToMacroString()),
}).ToArray();
var versionFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inputPath))!, "ffxivgame.ver");
var report = new { GameVersion = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "unknown", Language = "Korean", Contracts = contracts };
var output = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
await File.WriteAllTextAsync(output, json); Console.WriteLine(json);
if (contracts.Any(c => !c.Valid)) throw new InvalidDataException("Cause contracts changed; review the per-message bindings before enabling classification.");
