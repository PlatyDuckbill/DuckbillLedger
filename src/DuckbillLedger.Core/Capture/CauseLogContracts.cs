using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public enum CauseActor { Unknown, Local, Other }

/// <summary>Callback-owned numbers and actor verdict only. Never contains chat text or identity.</summary>
public sealed record CauseLog(ObservationId Id, Guid Receipt, uint LogId, CauseActor Actor,
    AssetKey Asset, long Quantity, long Gil, DateTimeOffset ObservedAt, long MonotonicTicks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AssetKey? CounterAsset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long CounterQuantity = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CraftRecipeEvidence? CraftRecipe = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MeldLosses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CapturePlace? Place = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Loot = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Finish = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint Quest = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Drop = false);
public readonly record struct CauseLogBinding(int Item = 0, int? Quantity = null, int? Gil = null,
    int? CounterItem = null, int? CounterQuantity = null, bool WalletOnly = false, int QuantityOffset = 0, bool EventItem = false);

public static class CauseLogContracts
{
    public const string LogSource = "character-cause/log/v1";
    public const string FlowSource = "character-causes/v1";
    // KR 2026.11.25 sheet, UTF-8 ToMacroString. Per-message semantic contract, never a DLL/build gate.
    public static readonly FrozenDictionary<uint, string> Expected = new Dictionary<uint, string>
    {
        [1258] = "FC433FDB740DA8665DED8FC15268AA5325016166159DAFF95D75501676CC87E1",
        [1605] = "FC433FDB740DA8665DED8FC15268AA5325016166159DAFF95D75501676CC87E1",
        [1798] = "FC433FDB740DA8665DED8FC15268AA5325016166159DAFF95D75501676CC87E1",
        [2163] = "D78A844465900ED4DCC74AA75B15BEEE4A4F16F9704CDC53C06D12856C215143",
        [2244] = "875714E241B8943E3A8E2895CA255525AA6CC573C8AFCE446C4AECA88C7D9939",
        [2246] = "989205DACDDEABED07ABC42F0961733B0E418D165B834294CB945FFD40B5FAA9",
        [535] = "3126BC5E2A86CA7C67FC6E8DEE50FF65F814845623C1B4504DEE4D9E02D6F259",
        [750] = "139AD730C7ABC81DF938C3A1A37D2B1E501A50F5A38AC9FBDAB642E034D967B2",
        [751] = "722C3F10BDC733921919CDDCA356179BAF1A5037930DD24863225F62738B6143",
        [1049] = "139AD730C7ABC81DF938C3A1A37D2B1E501A50F5A38AC9FBDAB642E034D967B2",
        [1050] = "722C3F10BDC733921919CDDCA356179BAF1A5037930DD24863225F62738B6143",
        [1232] = "77859774FDBC19424423BC2BE8CAE87E9BBAC2C17A6AFC402EAE0625CCF41A61",
        [1233] = "AC659C37E74B266152CE44E39DC18D1C98AFBC6D1583D18442CE6A4922B46E30",
        // Added to the loot list. Read as DutyLoot and never matched with a quantity.
        [DutyLoot.ListMessage] = "1930140E0B1517182E7457E6CEE206693540C13758DD0C9E5F8364EA6C9A98F2",
        [1687] = "549C6F9ADB1335AFC8DA7938E471B3821BC6B673B36F71668B390F7837C2D365",
        [1688] = "0A130844A1E8D12F12FD69153AE095E1A71E602F1D8D1533E97520669700B977",
        [720] = "69289E858EFC63893CA079380165FD9D182E63D7F268501D20426115454339D1",
        [1156] = "E52E768B3FDFCD13FD66801AC25039D0B0BA556AF9E813AB46BED371CC966102",
        [1157] = "A8764998346FD724EC87B777560AABFDABFFC43E36CB2566FD756218ADC09AFC",
        [1158] = "1AB9F1B42216EDE36FAAAA587B9BA6658DFAAAD5BCDE9B4C27FB883269DA7EB0",
        [1159] = "3952C8CBE9F650709F39A27102930D1896F51F2DB9E4109632C31E11DAD24872",
        [1200] = "54C0B622F2A4DD74973AEA956EF62A1679B7D189DC92D6488AEF327519966762",
        [3553] = "CFACF05210151F8542A93AF44A7969202DCB499AA1D45CDD95C60D8D8542A397",
        [4321] = "9C5AA8EE67A1F790507277A1F8121155FE07FD9CBC57A7B05998833FF9CA4AA3",
        [4322] = "A293443A4F623F28CE7E794D1B5F804D57D21A6F21C6A749B1C538E665748314",
        [4323] = "3B60F1812ED350292008949386277DBC7186B6D74DF1A75D34689835AB3AE85D",
        [3554] = "FC1A3533DA7CA3FC9E53B3F4914B6C95B6A63A3A4EE368EFA8A2E1FC6720784B",
        [3555] = "494AA763132D658FF6DDA5CD3F9FEB8F7F71B5C47C1BC90F65B452D353C5A9D9",
        [5921] = "B7477853E4C4D5CB17B782FD789DE529F9101FF3FA152C4375361B70A88E3857",
        [27] = "46D234FF0ABCA537D8BA65D42EC94105756FB488845EF58A2C83323712AA44FA",
        [28] = "7D08DF552CDBA69A338F8CCF6BE150CC5B284EB976FD94AFA9CB16ED72A5EF08",
        [1215] = "14EA42A3820638E2BE79BE4F189CC220995493F586133D49D1846811F66FBC32",
        [1946] = "05AD6186B8E3243E95729AEA96B09FB44A759988A200A0EAF4A31FCFABE7FD0D",
        [4298] = "299F7093CBAA3D947D4F9FA20CAB74CEB3A9A672017BD7D38239CBE1203F6467",
        [11580] = "31F7FE2D15017F374ED0C5BACA30F7F828868CC5EE49E03F7176332AA2427A0B",
        [1201] = "E238774F971B8090274BD29A556B3B8DF9A3FF4C1B90D831D0922E1F2B698E7D",
        [1202] = "1AD89E213ADE59691F3DFEFDC2A191CE16B67D81260251BE26BF2167614DBA89",
        [1283] = "3FA8F375665387A8E49B6059FEB392F880E8D19F6BDC8927B1ABEE5CD2AFA094",
        [4334] = "AFA1E354C37BA1B6ADF8E149DB3D708CD8EC43DD277F97203C708CD23D2EC0D8",
        [7972] = "5F46108D7C43636D6FB3B79D21B98DC4C4D9033C37899078936FD5BDA0CC1644",
        [10508] = "67105900164C88F0FE59CEE4DE66F9D905E81CC84EC2EA04A06BB159B6099F72",
        [10920] = "6AFDDEA57C7126D3D0E87445E1935AE2404357A8964A783E8C4E0B6C5E44AD5E",
        [10921] = "BDF4A43DFDD160DAC747421103B9721B5EE6854250F6E26E7308971828F41906",
        [734] = "F7ABD4F045BDDD57C79DBA6FE709E692AC8B058172DC82BDA2624DB0BBF9A9A9",
        [735] = "8BA6AB74BD9F5B5518813221A83A5DD2F0E0BF387B160ECAB2521BD39142AAB8",
        // Gil with a named reason. 1602 names a completed quest and has no amount.
        [673] = "2D13D3F7B17FA1AE5679440876679DA762C1F16261E9330C7B347A9FA826FAB8",
        [675] = "B84BA63AE58945DF5C562ACB69AA05F8FA54C815BF92B8C6F920AF0F7B5B9DA3",
        [1417] = "48D7B8860FC5E858855FF9939024113B89E2C25540222EC0A205CD8A43F9F171",
        [1602] = "47C10A459436A5CA06D0514FA7C5DDA88077642F0F00415F39AA6E03879E7879",
        [1689] = "B4905FBD3A589E2A44E7E475453734C244F6C1FBE6C56646815485A79B731460",
        [1853] = "9ED3AF9A9CE9D1A0E7130EC135C09F9D6CEC9E4321ABF6AAD4093795D38E757A",
        [1856] = "76ED231B71ACA7A0683D301FE41C27ECA5BD3BA2F67087DDF4DA9D66744AD06F",
        [4590] = "20429841376DEB6AD26082E190DFEFAD6599354598AD1CA4123865AE5A56677A",
        [6043] = "549C6F9ADB1335AFC8DA7938E471B3821BC6B673B36F71668B390F7837C2D365",
        [6080] = "61467AA89CB59FB343694C6F3BB3A6502B0EC3A6861AA02CE9E95EB58BED73FE",
        [7993] = "693944E64C9DB8B9F255ECC2C5B8DD1D7C348A6FCF90CDC855305F066352736A",
        [10106] = "178615567250E90F52AAE007275E03802B9BE7DF8E101FC7C72AD843ABECA26D",
        [10922] = "047104A1F1333A5DC90F7B809B559FE19D6798EEFBFC5CD59E98361F11E816F3",
        [10923] = "45513A1551ECE33691C94533C483E4417FB0DD39324AC657DE90C457156ECC04",
        // Currencies. Read as ItemNotice, because a wallet is a record of its own.
        [657] = "0D4F69786C0C7599C473B1A2C8202ECD4D43798895A2A6E40979AB5B8B9D3D77",
        [1300] = "380C0B972585AFA604A3AD5E1F92811FBC7822C214F896FCF633EEEBA123B8ED",
        [1783] = "F51ED4BAAAD93360DDC251B37831B37A86A3856BB804283748BC56175DA9B305",
        [2164] = "E9C8799DFE76AE67ECAFFB691FB39511635290C6A223FD47B168E498C2B721C6",
        [2165] = "E9C8799DFE76AE67ECAFFB691FB39511635290C6A223FD47B168E498C2B721C6",
        [3538] = "4D6F0CD66B438D32C69A13479D23AEC3341F4A18C2630DF7CD855F7277F8A5B6",
        [3599] = "EDEC244C59107957982ED4AEFB429D884E042882389A92A495E6C545710ACCB1",
        [3987] = "0D4F69786C0C7599C473B1A2C8202ECD4D43798895A2A6E40979AB5B8B9D3D77",
        [4413] = "0D4F69786C0C7599C473B1A2C8202ECD4D43798895A2A6E40979AB5B8B9D3D77",
        [4592] = "93D4B7CCD913081CE635EB7362ED34C90ADD408E8B0604FDCE6B95121CF66D25",
        [4593] = "6B5D434B0A328C6B3EA6EFC4159EA5FBAD83816BC0BD502426134E1E8F74D2AF",
        [4735] = "2AB89C52F01FCEF661C0B5C60D28821BB06CFAE733E695E716C7F104D7C15412",
        [4765] = "7E734AF1DF8A0B44595889BB8416C5204EF586834B86B65E9BC888CA09E54E98",
        [5200] = "CF5C00A6CA2BE8E517F49EFFD5E05AAF1D864F0912E469C10F0F1FE1DE327FEE",
        [5202] = "CF5C00A6CA2BE8E517F49EFFD5E05AAF1D864F0912E469C10F0F1FE1DE327FEE",
        [5204] = "CF5C00A6CA2BE8E517F49EFFD5E05AAF1D864F0912E469C10F0F1FE1DE327FEE",
        [5244] = "0D4F69786C0C7599C473B1A2C8202ECD4D43798895A2A6E40979AB5B8B9D3D77",
        [5247] = "E9C8799DFE76AE67ECAFFB691FB39511635290C6A223FD47B168E498C2B721C6",
        [5268] = "E591F8154A6BE93EC40C36EB29AC69295016C1C24A277BF83D0AF2C32E2208D2",
        [5751] = "E9C8799DFE76AE67ECAFFB691FB39511635290C6A223FD47B168E498C2B721C6",
        [11598] = "7E734AF1DF8A0B44595889BB8416C5204EF586834B86B65E9BC888CA09E54E98",
        // What a person found in an item, and the key item that a map became. The last one is read as ItemOpened.
        [7431] = "B0FE9AB4AD0A4D3B74D05AB2B70B9B3366CEDB11540FDC7343D570CA0829A327",
        [7433] = "5F864C381D09BDCFA631C12F2404140518DD843E8D82A7D07BFD03D167A5019B",
        [ItemOpened.DecipherMessage] = "6C218B4BE41E47FC8D2C72E7141F55A7B790117677C2330D113FA43091E7DD06",
        // Items with a named reason: the company chest, fishing, lotteries, the bonus of a server, and items that were used up.
        [1238] = "57A3688C08D81CE6CC5CDF6F2DACCF863696854F012DD25A8E518A65F2702F69",
        [1415] = "4D5CCC29B54444798C3E5848CF58488DFE406A3F405A6CCCC80902EFA18DC8C4",
        [1416] = "28716AB03B48AD16FE6FE889E9B648416A41BB7EB2331FE8F0C54E4D3EC7C887",
        [1851] = "701F58AF3698BC313C8ED72C46B9F7913C6D3C57D30D0C156539280B227B9414",
        [1852] = "A69D39488065E3644DFB4B7D36C8ECDEEFFBAA0F1C8385FDEC0C9893F12A5515",
        [1854] = "7584799DE33908CE06887AC9A8E779EB196D206128C14FA80FF28C80B45BDC61",
        [1855] = "DC49E4C9F9A23667FF27DD3D6D986B3FC67B55FBFF0C1309F0C7ABA26AAA7766",
        [1948] = "B7C5A315623A61081C57A2977B85F240DA43E6725C547A1693DBACF0C96339B8",
        [3512] = "0C69604FF039F1379134904BC66924C23A9FBC1D9AE5DE577690B5C20C8877E3",
        [3559] = "474ED47D321F1CC5C3E4E2284E63AF8F51E12316584F7198983599D18759EF74",
        [3576] = "E5F9666B0BE297A7CFE361356AC47C4ACE6566F3427CA947BB28475BC1EA85AA",
        [3577] = "BB17EDA702E4AF3D2340E25F252256DB19DAF4D4226C0017FD536B2B80555A87",
        [3988] = "02129D615559C66B07742589E719588618CD97D11CF5A97303477BAF91AA35CE",
        [4591] = "321D904E6DABF6EAF021FDA4B8F6FFE3F3DF245678872C4893D2C5A25C95B1AC",
        [5841] = "33DCC4C36B994CB96A6817465665B59C58FB70E641E122739A317386A50DFF13",
        [9489] = "33DCC4C36B994CB96A6817465665B59C58FB70E641E122739A317386A50DFF13",
        [10800] = "8A388641A1DAA729EDA8B054786D652ECE67B006AC55C58A9D5223AA6A8A05BA",
        [11255] = "3DC55768D84DB85A14B9A24A5D0B21289898EBE08AA3B2EF302ACC5A25013492",
        // Sales pay a retainer. They are read as MarketSale and never matched with the wallet.
        [MarketSales.Several] = "25DBFEFAF5C363794DD185F62CDF1E337C2F3B03C11BED4B98F276DCA94946C8",
        [MarketSales.One] = "D76F1F1D0DDD00DD4B47AB9564F65E68476E364F641AEE593BC8E6E6DF2236BC",
    }.ToFrozenDictionary();

    public static bool Validate(uint id, string? macro) => macro is not null && Expected.TryGetValue(id, out var expected) &&
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(macro))) == expected;

    public static FlowCause Cause(uint id) => id switch
    {
        2246 => FlowCause.RouletteBonus, 2244 => FlowCause.AdventurerBonus, 2163 => FlowCause.FirstTimeBonus,
        1258 or 1605 or 1798 => FlowCause.GilObtained,
        535 or 1238 or 4591 or 5841 or 9489 or 11255 => FlowCause.ItemUse, 750 or 751 or 1049 or 1050 or 1232 or 1233 => FlowCause.ItemObtained,
        1688 => FlowCause.NpcSale, 1687 or 1689 => FlowCause.NpcPurchase, 720 => FlowCause.ItemDiscard,
        1156 or 1157 or 1158 or 1159 => FlowCause.CraftResult, 4321 => FlowCause.DesynthesisInput,
        3553 => FlowCause.ReductionInput, 1200 or 5921 => FlowCause.MateriaExtraction,
        4322 or 4323 => FlowCause.DesynthesisResult, 3554 or 3555 => FlowCause.ReductionResult,
        27 or 28 or 675 => FlowCause.MailReceived, 673 => FlowCause.MailSent, 1415 or 1416 or 1417 => FlowCause.ServerBonus, 1853 => FlowCause.CompanyChestPut, 1856 => FlowCause.CompanyChestTaken,
        4590 or 6080 => FlowCause.GilSpent, 6043 => FlowCause.MannequinPurchase, 7993 => FlowCause.Donation, 10106 => FlowCause.RepairReward, 10922 or 10923 => FlowCause.Received,
        1851 or 1852 => FlowCause.CompanyItemPut, 1854 or 1855 => FlowCause.CompanyItemTaken, 3512 or 3559 or 3576 or 3577 => FlowCause.FishCaught, 3988 or 10800 => FlowCause.PrizeWon,
        1215 or 1946 or 1948 or 4298 or 11580 => FlowCause.ItemExchange,
        1201 => FlowCause.MateriaMeld, 1202 => FlowCause.MateriaLoss, 10508 => FlowCause.DyeUse,
        1283 or 4334 or 7972 or 10920 or 10921 => FlowCause.ItemHandedOver,
        734 or 735 => FlowCause.MarketPurchase, 7431 or 7433 => FlowCause.ItemAppraised, _ => FlowCause.Unspecified,
    };

    /// <summary>The message says why the item came. It wins over a second message that only says that the same item came.</summary>
    public static bool NamesArrival(uint id) => Cause(id) is FlowCause.ItemAppraised or FlowCause.ServerBonus or FlowCause.CompanyItemTaken or FlowCause.FishCaught or FlowCause.PrizeWon;

    /// <summary>Received by gathering. Such an item is not from a coffer or an enemy that happens to be near.</summary>
    public static bool Gathered(uint id) => id is 1049 or 1050;

    /// <summary>A generic gil notification received inside a duty is kept as its own source. It says
    /// where the gil arrived, not that it was a clear reward. Records without a place stay generic.</summary>
    public static FlowCause Cause(CauseLog log) => Cause(log.LogId) is var cause && cause == FlowCause.GilObtained &&
        log.Place is { Duty: > 0 } ? FlowCause.DutyGil : cause == FlowCause.GilObtained && log.Quest > 0 ? FlowCause.QuestGil : cause == FlowCause.ItemObtained && log.Loot ? FlowCause.DutyLoot :
        cause == FlowCause.ItemObtained && log.Finish ? FlowCause.DutyFinish : cause == FlowCause.ItemObtained && log.Drop ? FlowCause.EnemyDrop : cause;

    public static CauseLogBinding Binding(uint id) => id switch
    {
        2163 or 2244 or 2246 => new(Quantity: 1, WalletOnly: true),
        1258 or 1605 or 1798 => new(Quantity: 0, WalletOnly: true),
        734 or 751 or 1050 or 1233 or 720 or 1157 or 1159 or 27 or 4323 or 3555 or 7433 or 1416 or 1852 or 1855 or 3988 or 10800 or 5841 or 9489 or 11255 => new(Quantity: 1),
        3559 or 3577 => new(Quantity: 3),
        1687 or 1688 or 1689 or 6043 or 7993 => new(Quantity: 1, Gil: 2), 28 or 673 or 675 or 1417 or 1853 or 1856 or 4590 or 6080 or 10106 or 10923 => new(Quantity: 0, WalletOnly: true),
        1215 => new(CounterItem: 1, CounterQuantity: 2), 1946 or 1948 => new(Quantity: 1, CounterItem: 2, CounterQuantity: 3),
        4298 => new(Item: 1, Quantity: 2, CounterItem: 0), 11580 => new(Quantity: 1, CounterItem: 2),
        1201 => new(Item: 1, Quantity: 2, QuantityOffset: 1), 1202 => new(Item: 1, Quantity: 2), 10508 => new(Item: 2),
        4334 or 10920 or 10922 => new(Quantity: 1), 10921 => new(Quantity: 0, WalletOnly: true), 7972 => new(EventItem: true), _ => new(),
    };
    public static bool TryQuantity(uint id, int raw, out int quantity)
    {
        quantity = 0; var offset = Binding(id).QuantityOffset;
        // The prize messages show a count from two on. Below that the text says one.
        if (raw == 0 && Cause(id) == FlowCause.PrizeWon) raw = 1;
        if (Cause(id) == FlowCause.Unspecified || raw < 0 || raw > int.MaxValue - offset) return false;
        quantity = raw + offset; return quantity > 0;
    }
    public static bool HasQuantityParameter(uint id) => Binding(id).Quantity is not null;
    public static AssetKey? SecondaryAsset(CauseLog log) => log.CounterAsset ?? (log.Gil > 0 ? new AssetKey(AssetNamespace.Item, 1) : null);
    public static long SecondaryQuantity(CauseLog log) => log.CounterAsset is not null ? log.CounterQuantity : log.Gil;
    public static bool IsCurrency(AssetKey asset) => asset.Namespace == AssetNamespace.Item && asset.Id is >= 1 and <= 19;
    public static string QuantitySource(AssetKey asset) => asset.Namespace == AssetNamespace.EventItem ? CharacterKeyItemsProjector.Source : CharacterInventoryProjector.Source;
    public static string QuantitySource(AssetKey asset, LedgerDomain domain) =>
        asset.Namespace == AssetNamespace.Item && CharacterArmouryProjector.Containers.Contains(domain.Container)
            ? CharacterArmouryProjector.Source : asset.Namespace == AssetNamespace.Item && CharacterCurrencyProjector.TryWallet(domain.Container, out var wallet) && wallet == asset.Id ? CharacterCurrencyProjector.Source : QuantitySource(asset);
    public static bool AllowsQuantity(AssetKey asset, LedgerDomain domain, CharacterKey character, string source, FlowCause cause = FlowCause.Unspecified) =>
        asset.IsValid && domain.Kind == "character" && domain.OwnerId == character.ContentId &&
        (asset.Namespace == AssetNamespace.EventItem ? source == CharacterKeyItemsProjector.Source && domain.Container == 2004 :
            asset.Namespace == AssetNamespace.Item && (source == CharacterInventoryProjector.Source &&
                (asset.Id == 1 ? domain.Container == 2000 : domain.Container is >= 0 and <= 3 || asset.Id is >= 2 and <= 19 && domain.Container == 2001) ||
                source == CharacterCurrencyProjector.Source && cause is FlowCause.CurrencyObtained or FlowCause.ItemExchange or FlowCause.ItemOpened or FlowCause.CardSale or FlowCause.LotteryTicket or FlowCause.CardMatch or FlowCause.WeeklyLottery or FlowCause.PointExchange && ItemNotice.IsWallet(asset) && domain.Container == CharacterCurrencyProjector.WalletContainer(asset.Id) ||
                source == CharacterArmouryProjector.Source && cause is FlowCause.ItemExchange or FlowCause.DesynthesisInput or FlowCause.MarketListing or FlowCause.DutyLoot or FlowCause.DutyFinish or FlowCause.RetainerItem or FlowCause.SaddlebagItem or FlowCause.ItemOpened or FlowCause.ItemAppraised or FlowCause.EnemyDrop or FlowCause.CompanyItemPut or FlowCause.CompanyItemTaken or FlowCause.PrizeWon or FlowCause.ServerBonus && asset.Id > 19 &&
                !asset.IsCollectable && CharacterArmouryProjector.Containers.Contains(domain.Container)));
    public static int Direction(FlowCause cause) => cause is FlowCause.ItemUse or FlowCause.NpcSale or FlowCause.ItemDiscard or FlowCause.DesynthesisInput or FlowCause.ReductionInput or FlowCause.ItemExchange or FlowCause.MateriaMeld or FlowCause.MateriaLoss or FlowCause.DyeUse or FlowCause.ItemHandedOver or FlowCause.CompanyChestPut or FlowCause.CompanyItemPut or FlowCause.Donation or FlowCause.GilSpent or FlowCause.MailSent ? -1 : 1;
    public static FlowKind Kind(FlowCause cause, bool outflow) => cause is FlowCause.CraftResult or FlowCause.DesynthesisInput or FlowCause.ReductionInput or FlowCause.MateriaExtraction or FlowCause.ItemExchange or FlowCause.MateriaMeld or FlowCause.DyeUse or FlowCause.DesynthesisResult or FlowCause.ReductionResult or FlowCause.ItemOpened or FlowCause.ItemAppraised or FlowCause.MapDeciphered or FlowCause.CardSale
        ? FlowKind.Conversion : outflow ? FlowKind.Expenditure : FlowKind.Acquisition;

    public static bool IsValid(CauseLog log) => log is not null && log.Id.IsValid && log.Id.Source == LogSource &&
        log.Receipt != Guid.Empty && log.MonotonicTicks >= 0 && log.Place is not { IsValid: false } && Enum.IsDefined(log.Actor) && log.Actor != CauseActor.Other &&
        (!log.Loot && !log.Finish && !log.Drop || (log.Loot ? 1 : 0) + (log.Finish ? 1 : 0) + (log.Drop ? 1 : 0) == 1 && Cause(log.LogId) == FlowCause.ItemObtained &&
            log.Place is { } where && (where.Duty > 0 ? !log.Drop : !log.Finish && !Gathered(log.LogId))) &&
        (log.Quest == 0 || log.Quest > QuestGil.FirstQuest && Cause(log.LogId) == FlowCause.GilObtained && log.Place is not { Duty: > 0 }) &&
        log.Asset.IsValid && log.Asset.Namespace == (Binding(log.LogId).EventItem ? AssetNamespace.EventItem : AssetNamespace.Item) &&
        (!Binding(log.LogId).EventItem || !log.Asset.IsHq && !log.Asset.IsCollectable) && log.Asset.IsCollectable == (Cause(log.LogId) == FlowCause.ReductionInput) &&
        (log.Asset.Id != 1 || Binding(log.LogId).WalletOnly || Cause(log.LogId) == FlowCause.ItemExchange) && (!IsCurrency(log.Asset) || !log.Asset.IsHq && !log.Asset.IsCollectable) &&
        log.Quantity is > 0 and <= int.MaxValue && log.Gil is >= 0 and <= int.MaxValue &&
        (HasQuantityParameter(log.LogId) || log.Quantity == 1) &&
        (log.LogId is 1201 or 1202 ? log.MeldLosses is >= 0 && log.MeldLosses <= int.MaxValue - Binding(log.LogId).QuantityOffset &&
            log.Quantity == (long)log.MeldLosses.Value + Binding(log.LogId).QuantityOffset : log.MeldLosses is null) &&
        (log.CraftRecipe is null || Cause(log.LogId) == FlowCause.CraftResult && log.CraftRecipe.IsValid && log.CraftRecipe.Result == log.Asset.Id) &&
        (Cause(log.LogId) == FlowCause.ItemExchange ? log.CounterAsset is { IsValid: true, Namespace: AssetNamespace.Item, IsCollectable: false } counter &&
            counter != log.Asset && (!IsCurrency(counter) || !counter.IsHq) && log.CounterQuantity is > 0 and <= int.MaxValue &&
            (Binding(log.LogId).CounterQuantity is not null || log.CounterQuantity == 1) : log.CounterAsset is null && log.CounterQuantity == 0) &&
        (Cause(log.LogId) switch
        {
            // Personal numeric notifications; they identify a bonus, not every gil
            // earned in the duty. Actor Unknown is allowed, Other never is.
            FlowCause.RouletteBonus or FlowCause.AdventurerBonus or FlowCause.FirstTimeBonus or FlowCause.GilObtained =>
                log.Asset == new AssetKey(AssetNamespace.Item, 1) && log.Gil == 0,
            // Only the first of these messages names who used the item. The others are personal.
            FlowCause.ItemUse => (log.LogId != 535 || log.Actor == CauseActor.Local) && log.Gil == 0,
            FlowCause.ItemObtained or FlowCause.FishCaught => log.Actor == CauseActor.Local && log.Gil == 0,
            FlowCause.NpcSale or FlowCause.NpcPurchase or FlowCause.MarketPurchase or FlowCause.Donation or FlowCause.MannequinPurchase => log.Gil > 0,
            FlowCause.CompanyChestPut or FlowCause.CompanyChestTaken or FlowCause.RepairReward or FlowCause.GilSpent or FlowCause.MailSent =>
                log.Asset == new AssetKey(AssetNamespace.Item, 1) && log.Gil == 0,
            FlowCause.Received or FlowCause.ServerBonus => log.Gil == 0 && Binding(log.LogId).WalletOnly == (log.Asset == new AssetKey(AssetNamespace.Item, 1)),
            FlowCause.ItemDiscard or FlowCause.ItemAppraised or FlowCause.CompanyItemPut or FlowCause.CompanyItemTaken or FlowCause.PrizeWon => log.Gil == 0,
            FlowCause.CraftResult => log.Gil == 0 && (log.LogId is 1158 or 1159 || log.Actor == CauseActor.Local),
            FlowCause.DesynthesisInput => log.Actor == CauseActor.Local && log.Gil == 0,
            // Result messages have no actor/input/completion parameter. They prove only
            // this result notification, never the complete rewards or an input association.
            FlowCause.DesynthesisResult or FlowCause.ReductionResult => log.Gil == 0,
            FlowCause.ReductionInput => log.Actor == CauseActor.Local && log.Gil == 0 && !log.Asset.IsHq && log.Asset.Collectability is <= ushort.MaxValue,
            FlowCause.MateriaExtraction => log.Gil == 0 && (log.LogId == 5921 || log.Actor == CauseActor.Local),
            FlowCause.MailReceived => log.Gil == 0 && (!Binding(log.LogId).WalletOnly || log.Asset == new AssetKey(AssetNamespace.Item, 1)),
            FlowCause.ItemExchange => log.Gil == 0,
            FlowCause.MateriaMeld or FlowCause.MateriaLoss => log.Gil == 0 && !log.Asset.IsHq && log.Actor == CauseActor.Local,
            FlowCause.DyeUse => log.Gil == 0 && !log.Asset.IsHq,
            FlowCause.ItemHandedOver => log.Gil == 0 && (log.LogId != 1283 || log.Actor == CauseActor.Local) &&
                (!Binding(log.LogId).WalletOnly || log.Asset == new AssetKey(AssetNamespace.Item, 1)),
            _ => false,
        });
}
