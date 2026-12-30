using System.Text.Json;
using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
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
var mode = shopMode || currencyMode || keyMode || equipmentMode || causeCandidates || moneyCandidates || marketCandidates || personalMode || dresserMode || recipeMode;
if (!mode && args.Length != 2) throw new ArgumentException("Usage: GameDataChecks [--currencies|--key-items|--equipment|--cause-candidates|--money-candidates|--market-candidates|--personal|--dresser-contracts|--craft-recipes] <KR sqpack directory> <result JSON path>. Static files only.");
var inputPath = args[mode ? 1 : 0];
var outputPath = args[mode ? 2 : 1];
using var game = new GameData(Path.GetFullPath(inputPath), new LuminaOptions { DefaultExcelLanguage = Language.Korean });
if (shopMode)
{
    var offers = DuckbillLedger.Plugin.Capture.ShopSheets.Read(game.GetExcelSheet<TomestonesItem>()!, game.GetExcelSheet<SpecialShop>()!, game.GetExcelSheet<GCScripShopCategory>()!, game.GetSubrowExcelSheet<GCScripShopItem>()!);
    var lines = offers.Values.SelectMany(rows => rows).ToArray(); var names = game.GetExcelSheet<Item>()!; string Name(uint id) => names.TryGetRow(id, out var item) ? item.Name.ExtractText() : "";
    string Side(ImmutableArray<TradePart> parts) => string.Join(" + ", parts.Select(part => $"{Name(part.Asset.Id)}{(part.Asset.IsHq ? " HQ" : "")} {part.Count}"));
    var paidWith = lines.SelectMany(row => row.Costs).Where(part => ItemNotice.IsWallet(part.Asset)).GroupBy(part => part.Asset.Id).OrderBy(group => group.Key).Select(group => new { Id = group.Key, Name = Name(group.Key), Lines = group.Count() }).ToArray();
    // The purchase in the user's screenshot of 2026-12-31: 950 of the tomestone 48 for this book.
    var book = offers.TryGetValue(new(AssetNamespace.Item, 52581), out var known) && known.Any(row => row.Costs is [{ Asset.Id: 48, Count: 950 }] && row.Received is [{ Count: 1 }]);
    var report115 = JsonSerializer.Serialize(new { Items = offers.Count, Lines = lines.Length, MissingNames = lines.SelectMany(row => row.Costs.Concat(row.Received)).Count(part => Name(part.Asset.Id).Length == 0), PaidWith = paidWith, KnownPurchase = book,
        Examples = lines.Where((_, i) => i % Math.Max(1, lines.Length / 12) == 0).Select(row => $"{row.Shop}: {Side(row.Costs)} > {Side(row.Received)}").ToArray() }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!); await File.WriteAllTextAsync(destination, report115); Console.WriteLine(report115);
    if (!book || paidWith.Length < 5) throw new InvalidDataException("The price tables of the shops need review.");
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
    var companies = (game.GetExcelSheet<GrandCompany>() ?? throw new InvalidDataException("GrandCompany sheet unavailable.")).Where(c => c.RowId is >= 1 and <= 3).Select(c => new { c.RowId, Name = c.Name.ExtractText() }).ToArray();
    var currencyVersion = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inputPath))!, "ffxivgame.ver");
    var jsonCurrency = JsonSerializer.Serialize(new { GameVersion = File.ReadAllText(currencyVersion).Trim(), Language = "Korean", Currencies = currencies, Tomestones = tomes, Companies = companies }, new JsonSerializerOptions { WriteIndented = true });
    var destination = Path.GetFullPath(outputPath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    await File.WriteAllTextAsync(destination, jsonCurrency); Console.WriteLine(jsonCurrency);
    if (currencies.Any(c => !c.Valid)) throw new InvalidDataException("Supported currency sheet contract changed.");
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
