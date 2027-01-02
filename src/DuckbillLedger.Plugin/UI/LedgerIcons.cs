using System.Numerics;
using Dalamud.Bindings.ImGui;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Plugin.UI;

/// <summary>Where the pictures come from. It is asked in every frame, and a picture that is not loaded yet is no picture.</summary>
internal interface ILedgerIcons
{
    bool TryItem(AssetKey asset, out ImTextureID picture);
    /// <summary>The font that holds the characters of <see cref="Symbol"/>.</summary>
    ImFontPtr Symbols { get; }
}

/// <summary>Characters of the symbol font (Font Awesome, free solid). A name always stands next to a symbol.</summary>
internal enum Symbol : ushort
{
    None = 0,
    Home = 0xf015, Book = 0xf02d, Chart = 0xf200, Box = 0xf466, Gear = 0xf013,
    Plus = 0xf055, Minus = 0xf056, Balance = 0xf24e, Clock = 0xf017, Line = 0xf201, Search = 0xf002,
    Record = 0xf192, Screen = 0xf108, Data = 0xf1c0, Help = 0xf1cd,
    Unknown = 0xf059, Warning = 0xf071, Many = 0xf5fd, Start = 0xf024, Note = 0xf15c,
    Duty = 0xf6d9, Dice = 0xf522, Quest = 0xf70e, Enemy = 0xf714, Fish = 0xf578, Map = 0xf279, Prize = 0xf091, Gift = 0xf06b,
    Buy = 0xf07a, Sell = 0xf4c0, Market = 0xf54e, Tag = 0xf02b, Exchange = 0xf362, Coins = 0xf51e,
    Craft = 0xf6e3, Recycle = 0xf1b8, Flask = 0xf0c3, Gem = 0xf3a5, Dye = 0xf53f, Open = 0xf49e, Use = 0xf0d0, Discard = 0xf2ed, Bag = 0xf290,
    Travel = 0xf3c5, Ship = 0xf21a, Ticket = 0xf3ff, Cards = 0xf24d, Repair = 0xf0ad, Mail = 0xf0e0, Trade = 0xf2b5, Hand = 0xf4bd, Donate = 0xf4be,
    Retainer = 0xf562, Chocobo = 0xf52d, Company = 0xf187, Clothes = 0xf553, Key = 0xf084, Crystal = 0xf219, Shield = 0xf3ed, Person = 0xf007, Wallet = 0xf555,
}

/// <summary>One symbol and one colour for every source, so that lines of one kind are found at a glance.</summary>
internal static class LedgerSymbols
{
    private static Vector4 Adventure => LedgerColors.Violet;
    private static Vector4 Shop => LedgerColors.Information;
    private static Vector4 Making => LedgerColors.Cyan;
    private static Vector4 Service => LedgerColors.Pink;
    private static Vector4 World => LedgerColors.Orange;
    private static Vector4 Own => LedgerColors.Muted;

    public static (Symbol Symbol, Vector4 Color) Unknown => (Symbol.Unknown, LedgerColors.Muted);
    public static (Symbol Symbol, Vector4 Color) Duty => (Symbol.Duty, Adventure);
    public static (Symbol Symbol, Vector4 Color) Of(FlowCause? cause, MoneySourceGroup? group = null) => group == MoneySourceGroup.Duty ? Duty : cause switch
    {
        FlowCause.RouletteBonus => (Symbol.Dice, Adventure),
        FlowCause.AdventurerBonus or FlowCause.FirstTimeBonus => (Symbol.Gift, Adventure),
        FlowCause.DutyGil or FlowCause.DutyFinish => Duty,
        FlowCause.DutyLoot => (Symbol.Open, Adventure),
        FlowCause.NpcPurchase => (Symbol.Buy, Shop), FlowCause.NpcSale => (Symbol.Sell, Shop),
        FlowCause.MarketPurchase or FlowCause.MarketSale or FlowCause.MarketSaleAway or FlowCause.MannequinPurchase => (Symbol.Market, Shop),
        FlowCause.MarketListing => (Symbol.Tag, Own), FlowCause.ItemExchange => (Symbol.Exchange, Shop),
        FlowCause.CraftResult or FlowCause.Crafting => (Symbol.Craft, Making), FlowCause.DesynthesisInput or FlowCause.DesynthesisResult => (Symbol.Recycle, Making),
        FlowCause.ReductionInput or FlowCause.ReductionResult => (Symbol.Flask, Making),
        FlowCause.MateriaExtraction or FlowCause.MateriaMeld or FlowCause.MateriaLoss => (Symbol.Gem, Making), FlowCause.DyeUse => (Symbol.Dye, Making),
        FlowCause.Teleport => (Symbol.Travel, Service), FlowCause.Repair or FlowCause.RepairReward => (Symbol.Repair, Service),
        FlowCause.MailReceived or FlowCause.MailSent => (Symbol.Mail, Service), FlowCause.Received => (Symbol.Trade, Service),
        FlowCause.ItemHandedOver => (Symbol.Hand, Service), FlowCause.Donation => (Symbol.Donate, Service),
        FlowCause.QuestGil => (Symbol.Quest, World), FlowCause.EnemyDrop => (Symbol.Enemy, World), FlowCause.FishCaught => (Symbol.Fish, World),
        FlowCause.MapDeciphered => (Symbol.Map, World), FlowCause.PrizeWon => (Symbol.Prize, World), FlowCause.ServerBonus => (Symbol.Gift, World),
        FlowCause.ItemOpened => (Symbol.Open, World), FlowCause.ItemAppraised => (Symbol.Search, World),
        FlowCause.GilObtained or FlowCause.GilSpent or FlowCause.CurrencyObtained => (Symbol.Coins, World), FlowCause.ItemObtained => (Symbol.Bag, World),
        FlowCause.ItemUse => (Symbol.Use, World), FlowCause.ItemDiscard => (Symbol.Discard, Own),
        FlowCause.RetainerTransfer or FlowCause.RetainerItem => (Symbol.Retainer, Own), FlowCause.SaddlebagItem => (Symbol.Chocobo, Own),
        FlowCause.CompanyChestPut or FlowCause.CompanyChestTaken or FlowCause.CompanyItemPut or FlowCause.CompanyItemTaken => (Symbol.Company, Service),
        FlowCause.CardSale => (Symbol.Cards, Shop), FlowCause.PaidTravel => (Symbol.Ship, Service), FlowCause.ChocoboPorter => (Symbol.Chocobo, Service), FlowCause.MeldFee => (Symbol.Gem, Service),
        FlowCause.LotteryTicket or FlowCause.WeeklyLottery or FlowCause.EventFee => (Symbol.Ticket, World), FlowCause.PointExchange => (Symbol.Exchange, Shop), FlowCause.CardMatch => (Symbol.Cards, World),
        _ => Unknown
    };
}
