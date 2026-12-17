-- Idempotent Seed Script: 10 Categories, Locations (Warehouse + Quarantine + RMA + Team Vans),
-- 177 Clean AppSheet Inventory Items (excluding sentinel #1 None and merging duplicate CSS326 #150/#151),
-- Main Warehouse Opening Balances & Movements, and 3 Default Material Kits.

SET NOCOUNT ON;

-- 1. Seed Categories
;WITH SeedCategories (Code, Name, Description, DefaultTrackingMode, DefaultFieldScope, SortOrder) AS (
    SELECT N'FTTH',       N'FTTH',       N'Fiber-to-the-Home subscriber drop materials, patch cords, connectors, and ONT/ONU modems', 'CONSUMABLE',      'FTTH',       10 UNION ALL
    SELECT N'FOC',        N'FOC',        N'Fiber Optic Cable reels (1-Core drop cable and multi-core backbone FOC)',                 'CONSUMABLE',      'OSP',        20 UNION ALL
    SELECT N'CABLE_TIES', N'CABLE TIES', N'Nylon cable ties in all widths and lengths',                                              'CONSUMABLE',      'BOTH',       30 UNION ALL
    SELECT N'TAPE',       N'TAPE',       N'Electrical, 3M double-sided, packaging, caution, and reflectorized tapes',                'CONSUMABLE',      'BOTH',       40 UNION ALL
    SELECT N'OSP',        N'OSP',        N'Outside Plant pole hardware, closures, splitters, NAP boxes, and OSP tools',                'CONSUMABLE',      'OSP',        50 UNION ALL
    SELECT N'ETC',        N'ETC.',       N'General field consumables, label stickers, PPE, and hand/power tools',                    'BORROWABLE_TOOL', 'ADMIN_ONLY', 60 UNION ALL
    SELECT N'LADDER',     N'LADDER',     N'A-type, extension, and telescopic ladders',                                               'BORROWABLE_TOOL', 'ADMIN_ONLY', 70 UNION ALL
    SELECT N'EVENT',      N'EVENT',      N'Event Wi-Fi APs and portable network switches',                                            'BORROWABLE_TOOL', 'ADMIN_ONLY', 80 UNION ALL
    SELECT N'OFFICE',     N'OFFICE',     N'Office and technician laptops',                                                           'BORROWABLE_TOOL', 'ADMIN_ONLY', 90 UNION ALL
    SELECT N'SERVER',     N'SERVER',     N'Headend OLT, MikroTik/Arista/Juniper routers, optics, racks, ODF, and UPS equipment',     'ADMIN_INFRA',     'ADMIN_ONLY', 100
)
INSERT INTO dbo.InvCategories (Code, Name, Description, DefaultTrackingMode, DefaultFieldScope, SortOrder, IsActive, CreatedBy)
SELECT s.Code, s.Name, s.Description, s.DefaultTrackingMode, s.DefaultFieldScope, s.SortOrder, 1, N'migration'
FROM SeedCategories s
WHERE NOT EXISTS (SELECT 1 FROM dbo.InvCategories c WHERE c.Code = s.Code OR c.Name = s.Name);

-- 2. Seed Core Locations & Team Van Locations
;WITH SeedCoreLocations (Code, Name, LocationType, AllowNegativeOnFieldUsage) AS (
    SELECT N'MAIN_WAREHOUSE',       N'Main Warehouse',               'WAREHOUSE',  1 UNION ALL
    SELECT N'DEFECTIVE_QUARANTINE', N'Defective & Quarantine Store', 'QUARANTINE', 0 UNION ALL
    SELECT N'RMA_VENDOR',           N'Vendor RMA Holding',           'RMA_VENDOR', 0
)
INSERT INTO dbo.InvLocations (Code, Name, LocationType, TeamId, AllowNegativeOnFieldUsage, IsActive)
SELECT s.Code, s.Name, s.LocationType, NULL, s.AllowNegativeOnFieldUsage, 1
FROM SeedCoreLocations s
WHERE NOT EXISTS (SELECT 1 FROM dbo.InvLocations l WHERE l.Code = s.Code);

INSERT INTO dbo.InvLocations (Code, Name, LocationType, TeamId, AllowNegativeOnFieldUsage, IsActive)
SELECT
    N'VAN_' + t.Code,
    t.Name + N' Van',
    'TEAM_VAN',
    t.Id,
    1,
    t.IsActive
FROM dbo.Teams t
WHERE NOT EXISTS (SELECT 1 FROM dbo.InvLocations l WHERE l.TeamId = t.Id OR l.Code = N'VAN_' + t.Code);

-- 3. Seed 177 Clean AppSheet Inventory Items
IF OBJECT_ID(N'tempdb..#SeedInvItems') IS NOT NULL DROP TABLE #SeedInvItems;

CREATE TABLE #SeedInvItems (
    SkuCode              NVARCHAR(64)   NOT NULL,
    LegacyRowId          NVARCHAR(64)   NOT NULL,
    CategoryCode         NVARCHAR(50)   NOT NULL,
    ItemName             NVARCHAR(200)  NOT NULL,
    ItemDescription      NVARCHAR(300)  NULL,
    DisplayName          NVARCHAR(300)  NOT NULL,
    TrackingMode         VARCHAR(30)    NOT NULL,
    FieldScope           VARCHAR(20)    NOT NULL,
    StockUnit            VARCHAR(20)    NOT NULL,
    ConsumeUnit          VARCHAR(20)    NOT NULL,
    ConversionFactor     DECIMAL(12,4)  NOT NULL,
    OpeningStockInput    DECIMAL(14,3)  NOT NULL,
    ReorderLevelBase     DECIMAL(14,3)  NOT NULL,
    MaxPerOrderThreshold DECIMAL(14,3)  NULL,
    Notes                NVARCHAR(1000) NULL
);

INSERT INTO #SeedInvItems (
    SkuCode, LegacyRowId, CategoryCode, ItemName, ItemDescription, DisplayName,
    TrackingMode, FieldScope, StockUnit, ConsumeUnit, ConversionFactor,
    OpeningStockInput, ReorderLevelBase, MaxPerOrderThreshold, Notes
)
VALUES
-- CABLE TIES (8)
(N'CT-4X150',       N'2023100420230002',  N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 4X150',   N'CABLE TIE — 4X150',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 53,  500, 30, NULL),
(N'CT-8X250',       N'20240412095722000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 8X250',   N'CABLE TIE — 8X250',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 7,   200, 20, NULL),
(N'CT-4X250',       N'20240712094802000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 4X250',   N'CABLE TIE — 4X250',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 44,  500, 30, NULL),
(N'CT-4X300',       N'20240712094842000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 4X300',   N'CABLE TIE — 4X300',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 17,  300, 30, NULL),
(N'CT-76X200',      N'20240712094905000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 7.6X200', N'CABLE TIE — 7.6X200', 'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 0,   0,   20, NULL),
(N'CT-4X200',       N'20240726093950000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 4X200',   N'CABLE TIE — 4X200',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 19,  300, 30, NULL),
(N'CT-8X200',       N'20240820164336000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 8X200',   N'CABLE TIE — 8X200',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 15,  300, 20, NULL),
(N'CT-8X300',       N'20241209090527000', N'CABLE_TIES', N'CABLE TIE', N'CABLE TIE 8X300',   N'CABLE TIE — 8X300',   'CONSUMABLE', 'BOTH', 'PACK', 'PCS', 100, 10,  200, 20, NULL),

-- ETC. Consumables (3) + Borrowable Tools (24) = 27
(N'ETC-CRIMP-01',   N'2023100420230004',  N'ETC', N'CRIMPING TOOL',              N'CRIMPING TOOL',              N'CRIMPING TOOL',              'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-DCUT-01',    N'20240727135253000', N'ETC', N'DIAGONAL CUTTER',            N'DIAGONAL CUTTER',            N'DIAGONAL CUTTER',            'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-EXTW-01',    N'20231016172424',    N'ETC', N'EXTENSION WHEEL',            N'EXTENSION WHEEL',            N'EXTENSION WHEEL',            'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,   NULL, NULL),
(N'ETC-FTOOL-01',   N'2023100420230038',  N'ETC', N'FIBER TOOLKIT',              N'FIBER TOOLKIT',              N'FIBER TOOLKIT',              'BORROWABLE_TOOL', 'ADMIN_ONLY', 'SET',  'SET',  1, 0,   0,   NULL, NULL),
(N'ETC-FLASH-01',   N'20240801101708000', N'ETC', N'FLASHLIGHT',                 N'FLASHLIGHT',                 N'FLASHLIGHT',                 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 4,   1,   NULL, NULL),
(N'ETC-GRIND-01',   N'20240517082026000', N'ETC', N'GRINDER',                    N'GRINDER',                    N'GRINDER',                    'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-HAMM-01',    N'20240113103838000', N'ETC', N'HAMMER',                     N'HAMMER',                     N'HAMMER',                     'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-HHAT-01',    N'2023100420230006',  N'ETC', N'HARDHAT',                    N'HARDHAT',                    N'HARDHAT',                    'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-CLOUT-01',   N'20240130110937000', N'ETC', N'HEAD CLOUT NAIL',            N'HEAD CLOUT NAIL',            N'HEAD CLOUT NAIL',            'CONSUMABLE',      'BOTH',       'PCS',  'PCS',  1, 350, 50,  40,   NULL),
(N'ETC-HEADL-01',   N'20240801101731000', N'ETC', N'HEADLIGHT',                  N'HEADLIGHT',                  N'HEADLIGHT',                  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,   NULL, NULL),
(N'ETC-JACKH-01',   N'20240427171409000', N'ETC', N'JACK HAMMER',                N'JACK HAMMER',                N'JACK HAMMER',                'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,   NULL, NULL),
(N'ETC-MHAMM-01',   N'20240111092856000', N'ETC', N'MINI CLAW HAMMER',           N'MINI CLAW HAMMER',           N'MINI CLAW HAMMER',           'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-NIIMC-01',   N'2023100420230015',  N'ETC', N'NIIMBOT CABLE LABEL STICKER',N'NIIMBOT CABLE LABEL STICKER',N'NIIMBOT CABLE LABEL STICKER','CONSUMABLE',      'BOTH',       'ROLL', 'ROLL', 1, 7,   2,   2,    NULL),
(N'ETC-NIIML-01',   N'2023100420230014',  N'ETC', N'NIIMBOT LABEL STICKER',      N'NIIMBOT LABEL STICKER',      N'NIIMBOT LABEL STICKER',      'CONSUMABLE',      'BOTH',       'ROLL', 'ROLL', 1, 3,   2,   2,    NULL),
(N'ETC-NIIMP-01',   N'2023100420230018',  N'ETC', N'NIIMBOT PRINTER',            N'NIIMBOT PRINTER',            N'NIIMBOT PRINTER',            'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-PLIER-01',   N'20240108173632000', N'ETC', N'PLIERS',                     N'PLIERS',                     N'PLIERS',                     'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-VEST-01',    N'2023100420230007',  N'ETC', N'REFLECTORIZED PANDA VEST',   N'REFLECTORIZED PANDA VEST',   N'REFLECTORIZED PANDA VEST',   'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-SCREW-POS',  N'20240108174024000', N'ETC', N'SCREW DRIVER',               N'POSITIVE',                   N'SCREW DRIVER — POSITIVE',    'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-SCREW-NEG',  N'20240108174138000', N'ETC', N'SCREW DRIVER',               N'NEGATIVE',                   N'SCREW DRIVER — NEGATIVE',    'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,   NULL, NULL),
(N'ETC-SCUT-01',    N'20240108173809000', N'ETC', N'SIDE CUTTER',                N'SIDE CUTTER',                N'SIDE CUTTER',                'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-SHAMM-01',   N'20240111092312000', N'ETC', N'SLEDGE HAMMER',              N'SLEDGE HAMMER',              N'SLEDGE HAMMER',              'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-SNAT-01',    N'2023100420230060',  N'ETC', N'SNAT PURE SINE WAVE',        N'INVERTER WITH EXTERNAL BATTERY', N'SNAT PURE SINE WAVE — INVERTER', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'SET', 'SET', 1, 1, 0, NULL, NULL),
(N'ETC-TBOX-01',    N'2023100420230016',  N'ETC', N'TOOL BOX',                   N'TOOL BOX',                   N'TOOL BOX',                   'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,   NULL, NULL),
(N'ETC-TBAG-01',    N'2023100420230017',  N'ETC', N'TOOLKIT BAG',                N'TOOLKIT BAG',                N'TOOLKIT BAG',                'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-DRILL-01',   N'2023100420230019',  N'ETC', N'TOOLS WITH DRILL',           N'TOOLS WITH DRILL',           N'TOOLS WITH DRILL',           'BORROWABLE_TOOL', 'ADMIN_ONLY', 'SET',  'SET',  1, 2,   0,   NULL, NULL),
(N'ETC-WTBAG-01',   N'2023100420230013',  N'ETC', N'WAIST TOOL BAG',             N'WAIST TOOL BAG',             N'WAIST TOOL BAG',             'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),
(N'ETC-WMETER-01',  N'20231127141521000', N'ETC', N'WHEEL METER',                N'WHEEL METER',                N'WHEEL METER',                'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,   NULL, NULL),

-- EVENT (3)
(N'EVT-ES206GC-P',  N'20231017083405',    N'EVENT', N'RG-ES206GC-P',  N'RG-ES206GC-P',  N'RG-ES206GC-P',  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 3, 0, NULL, NULL),
(N'EVT-RAP2260E',   N'20231017083045',    N'EVENT', N'RG-RAP2260(E)', N'RG-RAP2260(E)', N'RG-RAP2260(E)', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 4, 0, NULL, NULL),
(N'EVT-RAP6202G',   N'20231017083250',    N'EVENT', N'RG-RAP6202(G)', N'RG-RAP6202(G)', N'RG-RAP6202(G)', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 2, 0, NULL, NULL),

-- FOC (8)
(N'FOC-1C-1KM',     N'2023100420230022',  N'FOC', N'1 CORE',   N'1KM FIBER OPTIC CABLE',           N'1 CORE — 1KM FIBER OPTIC CABLE',           'CONSUMABLE', 'FTTH', 'DRUM', 'METER', 1000, 24, 2000, 300,  NULL),
(N'FOC-12C-FIG8',   N'2023100420230025',  N'FOC', N'12 CORE',  N'FIGURE 8 FIBER OPTIC CABLE',      N'12 CORE — FIGURE 8 FIBER OPTIC CABLE',     'CONSUMABLE', 'OSP',  'DRUM', 'METER', 1000, 0,  0,    NULL, NULL),
(N'FOC-24C-FIG8',   N'2023100420230073',  N'FOC', N'24 CORE',  N'FIGURE 8 FIBER OPTIC CABLE',      N'24 CORE — FIGURE 8 FIBER OPTIC CABLE',     'CONSUMABLE', 'OSP',  'DRUM', 'METER', 1000, 1,  1000, NULL, NULL),
(N'FOC-24C-MINI',   N'20240809170405000', N'FOC', N'24 CORE',  N'MINI FIGURE 8 FIBER OPTIC CABLE', N'24 CORE — MINI FIGURE 8 FIBER OPTIC CABLE','CONSUMABLE', 'OSP',  'DRUM', 'METER', 1000, 2,  1000, NULL, NULL),
(N'FOC-48C-4KM',    N'2023100420230020',  N'FOC', N'48 CORE',  N'4KM FIGURE 8 FIBER OPTIC CABLE',  N'48 CORE — 4KM FIGURE 8 FIBER OPTIC CABLE', 'CONSUMABLE', 'OSP',  'DRUM', 'METER', 4000, 12, 4000, NULL, NULL),
(N'FOC-72C-4KM',    N'2023100420230021',  N'FOC', N'72 CORE',  N'4KM FIGURE 8 FIBER OPTIC CABLE',  N'72 CORE — 4KM FIGURE 8 FIBER OPTIC CABLE', 'CONSUMABLE', 'OSP',  'DRUM', 'METER', 4000, 3,  4000, NULL, NULL),
(N'FOC-96C-FIG8',   N'2023100420230071',  N'FOC', N'96 CORE',  N'FIGURE 8 FIBER OPTIC CABLE',      N'96 CORE — FIGURE 8 FIBER OPTIC CABLE',     'CONSUMABLE', 'OSP',  'DRUM', 'METER', 1000, 1,  1000, NULL, NULL),
(N'FOC-216C-4KM',   N'20231020170052',    N'FOC', N'216 CORE', N'4KM FIGURE 8 FIBER OPTIC CABLE',  N'216 CORE — 4KM FIGURE 8 FIBER OPTIC CABLE','CONSUMABLE', 'OSP',  'DRUM', 'METER', 4000, 3,  4000, NULL, NULL),

-- FTTH (24 = 15 Consumables + 6 Serialized CPE + 3 Borrowable Tools)
(N'FTTH-PC-APCAPC', N'2023100420230023',  N'FTTH', N'APC-SC TO APC-SC (GREEN)',          N'PATCH CABLE',           N'APC-SC TO APC-SC (GREEN) — PATCH CABLE',          'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 395,  50,  4,    NULL),
(N'FTTH-PC-APCUPC', N'2023100420230024',  N'FTTH', N'APC-SC TO UPC-SC (GREEN TO BLUE)',  N'PATCH CABLE',           N'APC-SC TO UPC-SC (GREEN TO BLUE) — PATCH CABLE',  'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 1171, 50,  4,    NULL),
(N'FTTH-BROT-TAPE', N'2023100420230009',  N'FTTH', N'BROTHER CASSETTE TAPE',             N'BROTHER CASSETTE TAPE', N'BROTHER CASSETTE TAPE',                           'CONSUMABLE',      'FTTH',       'ROLL', 'ROLL', 1, 46,   5,   2,    NULL),
(N'FTTH-BROT-PRNT', N'2023100420230008',  N'FTTH', N'BROTHER LABEL PRINTER',             N'BROTHER LABEL PRINTER', N'BROTHER LABEL PRINTER',                           'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'FTTH-CLIP-6MM',  N'20240419171720000', N'FTTH', N'CABLE CLIP 6MM',                    N'CABLE CLIP 6MM',        N'CABLE CLIP 6MM',                                  'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 115,  50,  50,   NULL),
(N'FTTH-FCLAMP',    N'2023100420230028',  N'FTTH', N'F-CLAMP',                           N'F-CLAMP',               N'F-CLAMP',                                         'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 1905, 100, 10,   NULL),
(N'FTTH-TROLLY',    N'2023100420230049',  N'FTTH', N'FIBER OPTIC TROLLY',                N'FIBER OPTIC TROLLY',    N'FIBER OPTIC TROLLY',                              'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'FTTH-FCLIP',     N'2023100420230010',  N'FTTH', N'FLAT CABLE CLIP',                   N'FLAT CABLE CLIP',       N'FLAT CABLE CLIP',                                 'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 0,    0,   50,   NULL),
(N'FTTH-HBRACKET',  N'2023100420230026',  N'FTTH', N'HOUSE BRACKET',                     N'HOUSE BRACKET',         N'HOUSE BRACKET',                                   'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 590,  50,  5,    NULL),
(N'ONT-HW-8145V5',  N'20240221103223000', N'FTTH', N'HUAWEI EG8145V5',                   N'DUAL BAND GPON MODEM',  N'HUAWEI EG8145V5 — DUAL BAND GPON MODEM',          'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 43,   10,  1,    NULL),
(N'FTTH-IOOBOX',    N'2023100420230030',  N'FTTH', N'IOO BOX',                           N'IOO BOX',               N'IOO BOX',                                         'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 1449, 50,  3,    NULL),
(N'FTTH-MIDSPAN',   N'2023100420230027',  N'FTTH', N'MID SPAN',                          N'MID SPAN',              N'MID SPAN',                                        'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 320,  30,  5,    NULL),
(N'ONT-OPTI-S',     N'2023100420230031',  N'FTTH', N'OPTI-S',                            N'DUAL BAND ONU MODEM',   N'OPTI-S — DUAL BAND ONU MODEM',                    'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 0,    0,   1,    NULL),
(N'FTTH-OPM-01',    N'2023100420230050',  N'FTTH', N'OPTICAL POWER METER',               N'OPTICAL POWER METER',   N'OPTICAL POWER METER',                             'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'FTTH-SC-CONN',   N'2023100420230029',  N'FTTH', N'SC CONNECTOR',                      N'SC CONNECTOR',          N'SC CONNECTOR',                                    'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 0,    0,   6,    NULL),
(N'FTTH-SC-COUPL',  N'20240523140828000', N'FTTH', N'SC-APC COUPLER',                    N'SC-APC COUPLER',        N'SC-APC COUPLER',                                  'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 140,  30,  4,    NULL),
(N'FTTH-SCREWTOX',  N'2023100420230011',  N'FTTH', N'SCREW AND TOX',                     N'SCREW AND TOX',         N'SCREW AND TOX',                                   'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 17,   20,  20,   NULL),
(N'FTTH-SENKO-SC',  N'20231201105314000', N'FTTH', N'SENKO SC CONNECTOR',                N'SENKO SC CONNECTOR',    N'SENKO SC CONNECTOR',                              'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 0,    0,   6,    NULL),
(N'FTTH-SUMI-SC',   N'20240517155217000', N'FTTH', N'SUMITOMO SC CONNECTOR',             N'SUMITOMO SC CONNECTOR', N'SUMITOMO SC CONNECTOR',                           'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 345,  50,  6,    NULL),
(N'FTTH-UT-XP6486', N'20240530121702000', N'FTTH', N'UT-XP6486-S',                       N'UT-XP6486-S',           N'UT-XP6486-S',                                     'CONSUMABLE',      'FTTH',       'PCS',  'PCS',  1, 2500, 100, 10,   NULL),
(N'ONT-ZTE-F670L',  N'20240217181932000', N'FTTH', N'ZTE F670L',                         N'DUAL BAND ONU MODEM',   N'ZTE F670L — DUAL BAND ONU MODEM',                 'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 43,   10,  1,    NULL),
(N'ONT-ZTE-HG260',  N'2023100420230032',  N'FTTH', N'ZTE HG260',                         N'DUAL BAND ONU MODEM',   N'ZTE HG260 — DUAL BAND ONU MODEM',                 'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 0,    0,   1,    NULL),
(N'ONT-ZTE-HG260P', N'20240210081908000', N'FTTH', N'ZTE HG260P',                        N'DUAL BAND ONU MODEM',   N'ZTE HG260P — DUAL BAND ONU MODEM',                'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 0,    0,   1,    NULL),
(N'ONT-ZTE-SF70L',  N'20231204141820000', N'FTTH', N'ZTE SF70L',                         N'DUAL BAND ONU MODEM',   N'ZTE SF70L — DUAL BAND ONU MODEM',                 'SERIALIZED_CPE',  'FTTH',       'PCS',  'PCS',  1, 0,    0,   1,    NULL),

-- LADDER (5)
(N'LAD-8FT-A',      N'2023100420230070',  N'LADDER', N'8 FT A-TYPE LADDER',     N'8 FT A-TYPE LADDER',     N'8 FT A-TYPE LADDER',     'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 1,  0, NULL, NULL),
(N'LAD-16FT-EXT',   N'20231129165645000', N'LADDER', N'16 FT EXTENSION LADDER', N'16 FT EXTENSION LADDER', N'16 FT EXTENSION LADDER', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 1,  0, NULL, NULL),
(N'LAD-24FT-EXT',   N'2023100420230069',  N'LADDER', N'24 FT EXTENSION LADDER', N'24 FT EXTENSION LADDER', N'24 FT EXTENSION LADDER', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 11, 2, NULL, NULL),
(N'LAD-28FT-EXT',   N'20231129165607000', N'LADDER', N'28 FT EXTENSION LADDER', N'28 FT EXTENSION LADDER', N'28 FT EXTENSION LADDER', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 2,  0, NULL, NULL),
(N'LAD-TELE',       N'20231204140516000', N'LADDER', N'TELESCOPIC LADDER',      N'TELESCOPIC LADDER',      N'TELESCOPIC LADDER',      'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 2,  0, NULL, NULL),

-- OFFICE (1)
(N'OFF-LAPTOP-01',  N'20231127140911000', N'OFFICE', N'LAPTOP', N'LAPTOP', N'LAPTOP', 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS', 'PCS', 1, 4, 0, NULL, NULL),

-- OSP (54 = 35 Consumables + 19 Borrowable Tools)
(N'OSP-RADIO-01',   N'20240111094240000', N'OSP', N'2-WAY RADIO',                  N'2-WAY RADIO',                       N'2-WAY RADIO',                  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,    0,   NULL, NULL),
(N'OSP-WRENCH-8',   N'20240111092703000', N'OSP', N'ADJUSTABLE WRENCH 8"',         N'ADJUSTABLE WRENCH 8"',              N'ADJUSTABLE WRENCH 8"',         'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-WRENCH-12',  N'20240111092834000', N'OSP', N'ADJUSTABLE WRENCH 12"',        N'ADJUSTABLE WRENCH 12"',             N'ADJUSTABLE WRENCH 12"',        'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-ALLEY-10',   N'20240615162009000', N'OSP', N'ALLEY ARM 10 PIN',             N'ALLEY ARM 10 PIN',                  N'ALLEY ARM 10 PIN',             'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 1,    1,   4,    NULL),
(N'OSP-ALLEY-26',   N'20240615161856000', N'OSP', N'ALLEY ARM 26',                 N'ALLEY ARM 26',                      N'ALLEY ARM 26',                 'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 3,    1,   4,    NULL),
(N'OSP-ALLEY-44',   N'20240514165010000', N'OSP', N'ALLEY ARM 44',                 N'ALLEY ARM 44',                      N'ALLEY ARM 44',                 'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 5,    1,   4,    NULL),
(N'OSP-BCUT-01',    N'20240108173921000', N'OSP', N'BLADE CUTTER',                 N'BLADE CUTTER',                      N'BLADE CUTTER',                 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 3,    0,   NULL, NULL),
(N'OSP-BOLTC-01',   N'20240113103411000', N'OSP', N'BOLT CUTTER',                  N'BOLT CUTTER',                       N'BOLT CUTTER',                  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-BRIDLE-01',  N'2023100420230039',  N'OSP', N'BRIDLE RING',                  N'BRIDLE RING',                       N'BRIDLE RING',                  'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 1400, 100, 20,   NULL),
(N'OSP-BUCKLE-12',  N'2023100420230040',  N'OSP', N'BUCKLES',                      N'BUCKLES 1/2inch',                   N'BUCKLES — 1/2inch',            'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 900,  100, 20,   NULL),
(N'OSP-BSLIT-01',   N'20240111092625000', N'OSP', N'BUFFER SLITTER',               N'BUFFER SLITTER',                    N'BUFFER SLITTER',               'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-POLE-30-7A', N'2023100420230072',  N'OSP', N'CONCRETE POLE - 30FT (7A)',    N'CONCRETE POLE - 30FT (7A)',         N'CONCRETE POLE - 30FT (7A)',    'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 28,   5,   5,    NULL),
(N'OSP-POLE-30-9',  N'20240422084753000', N'OSP', N'CONCRETE POLE - 30FT (9)',     N'CONCRETE POLE - 30FT (9)',          N'CONCRETE POLE - 30FT (9)',     'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 0,    0,   5,    NULL),
(N'OSP-DOME-24C',   N'20241130101736000', N'OSP', N'DOME CLOSURE 24C',             N'DOME CLOSURE 24C',                  N'DOME CLOSURE 24C',             'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 5,    2,   2,    NULL),
(N'OSP-DOME-48C',   N'20240503101354000', N'OSP', N'DOME CLOSURE 48C',             N'DOME CLOSURE 48C',                  N'DOME CLOSURE 48C',             'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 7,    2,   2,    NULL),
(N'OSP-DOME-72C',   N'2023100420230048',  N'OSP', N'DOME CLOSURE 72C',             N'DOME CLOSURE 72C',                  N'DOME CLOSURE 72C',             'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 6,    2,   2,    NULL),
(N'OSP-DOME-144C',  N'20231125143414000', N'OSP', N'DOME CLOSURE 144C',            N'DOME CLOSURE 144C',                 N'DOME CLOSURE 144C',            'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 0,    0,   2,    NULL),
(N'OSP-DOME-216C',  N'20231125143621000', N'OSP', N'DOME CLOSURE 216C',            N'DOME CLOSURE 216C',                 N'DOME CLOSURE 216C',            'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 6,    2,   2,    NULL),
(N'OSP-ENAPBOX',    N'20240201164214000', N'OSP', N'EMPTY NAP BOX',                N'EMPTY NAP BOX',                     N'EMPTY NAP BOX',                'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 174,  20,  5,    NULL),
(N'OSP-FSLIT-01',   N'20240111092550000', N'OSP', N'FIBER SLITTER',                N'FIBER SLITTER',                     N'FIBER SLITTER',                'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-CT08-01',    N'2023100420230036',  N'OSP', N'FUJIKURA CT08',                N'CLEAVER',                           N'FUJIKURA CT08 — CLEAVER',      'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-FUSION-01',  N'2023100420230035',  N'OSP', N'FUSION MACHINE',               N'FUSION MACHINE',                    N'FUSION MACHINE',               'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,    0,   NULL, NULL),
(N'OSP-GCLAMP',     N'20240415171100000', N'OSP', N'GROUND CLAMP',                 N'GROUND CLAMP',                      N'GROUND CLAMP',                 'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 8,    2,   4,    NULL),
(N'OSP-GROD',       N'20240415170859000', N'OSP', N'GROUNDING ROD',                N'GROUNDING ROD',                     N'GROUNDING ROD',                'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 7,    2,   4,    NULL),
(N'OSP-GGRIP-17',   N'2023100420230041',  N'OSP', N'GUY GRIP 1/7',                 N'GUY GRIP 1/7',                      N'GUY GRIP 1/7',                 'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 620,  50,  20,   NULL),
(N'OSP-GGRIP-316',  N'20240127153655000', N'OSP', N'GUY GRIP 3/16',                N'GUY GRIP 3/16',                     N'GUY GRIP 3/16',                'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 45,   10,  10,   NULL),
(N'OSP-JHOOK',      N'2023100420230042',  N'OSP', N'J-HOOK',                       N'J-HOOK',                            N'J-HOOK',                       'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 119,  20,  10,   NULL),
(N'OSP-KAMALONG',   N'20231130103304000', N'OSP', N'KAMALONG',                     N'KAMALONG',                          N'KAMALONG',                     'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-LCPBOX',     N'20231125135646000', N'OSP', N'LCP BOX',                      N'LCP BOX',                           N'LCP BOX',                      'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 0,    0,   2,    NULL),
(N'OSP-LCPSPL-1X8', N'2023100420230034',  N'OSP', N'LCP SPLITTER',                 N'LCP SPLITTER 1X8',                  N'LCP SPLITTER — 1X8',           'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 41,   5,   4,    NULL),
(N'OSP-LBELT-01',   N'20240420171125000', N'OSP', N'LIFTING BELT',                 N'LIFTING BELT',                      N'LIFTING BELT',                 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-LOOPH',      N'2023100420230043',  N'OSP', N'LOOP HOLDER',                  N'LOOP HOLDER',                       N'LOOP HOLDER',                  'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 44,   10,  10,   NULL),
(N'OSP-MBOLT-4',    N'2023100420230044',  N'OSP', N'MACHINE BOLT 4"',              N'MACHINE BOLT 4"',                   N'MACHINE BOLT 4"',              'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 97,   20,  10,   NULL),
(N'OSP-MBOLT-6',    N'20240127154449000', N'OSP', N'MACHINE BOLT 6"',              N'MACHINE BOLT 6"',                   N'MACHINE BOLT 6"',              'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 333,  30,  10,   NULL),
(N'OSP-MBOLT-8',    N'20240127154523000', N'OSP', N'MACHINE BOLT 8"',              N'MACHINE BOLT 8"',                   N'MACHINE BOLT 8"',              'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 271,  30,  10,   NULL),
(N'OSP-NAPBOX',     N'2023100420230033',  N'OSP', N'NAP BOX',                      N'NAP BOX',                           N'NAP BOX',                      'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 0,    0,   4,    NULL),
(N'OSP-NAPSPL-1X16',N'20240201164753000', N'OSP', N'NAP SPLITTER',                 N'NAP SPLITTER 1X16',                 N'NAP SPLITTER — 1X16',          'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 133,  15,  4,    NULL),
(N'OSP-OTDR-01',    N'2023100420230037',  N'OSP', N'OTDR',                         N'OPTICAL TIME DOMAIN REFLECTOMETER', N'OTDR',                         'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,    0,   NULL, NULL),
(N'OSP-PCLAMP-CA',  N'2023100420230045',  N'OSP', N'POLE CLAMP CA',                N'POLE CLAMP CA',                     N'POLE CLAMP CA',                'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 147,  20,  10,   NULL),
(N'OSP-PCLAMP-CA8', N'20240726114324000', N'OSP', N'POLE CLAMP CA 8/10',           N'POLE CLAMP CA 8/10',                N'POLE CLAMP CA 8/10',           'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 12,   5,   10,   NULL),
(N'OSP-PCLAMP-DEG', N'20240127155206000', N'OSP', N'POLE CLAMP DEG',               N'POLE CLAMP DEG',                    N'POLE CLAMP DEG',               'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 54,   10,  10,   NULL),
(N'OSP-PCLAMP-DEG8',N'20240709151930000', N'OSP', N'POLE CLAMP DEG 8/10',          N'POLE CLAMP DEG 8/10',               N'POLE CLAMP DEG 8/10',          'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 48,   10,  10,   NULL),
(N'OSP-PDIGGER',    N'20240424090030000', N'OSP', N'POLE DIGGER',                  N'POLE DIGGER',                       N'POLE DIGGER',                  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,    0,   NULL, NULL),
(N'OSP-RATCHET',    N'20231130103242000', N'OSP', N'RATCHET',                      N'RATCHET',                           N'RATCHET',                      'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-SBELT',      N'20231129165420000', N'OSP', N'SAFETY BELT',                  N'SAFETY BELT',                       N'SAFETY BELT',                  'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 5,    1,   NULL, NULL),
(N'OSP-SKNIFE',     N'20241116145136000', N'OSP', N'SKINNING KNIFE',               N'SKINNING KNIFE',                    N'SKINNING KNIFE',               'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-STRAP',      N'20231020161345',    N'OSP', N'STAINLESS STRAP',              N'STAINLESS STRAP',                   N'STAINLESS STRAP',              'CONSUMABLE',      'OSP',        'ROLL', 'ROLL', 1, 24,   4,   2,    NULL),
(N'OSP-STPOLE',     N'20240503100122000', N'OSP', N'STEEL POLE',                   N'STEEL POLE',                        N'STEEL POLE',                   'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 160,  20,  5,    NULL),
(N'OSP-STRANDC',    N'20240415171017000', N'OSP', N'STRAND CLAMP',                 N'STRAND CLAMP',                      N'STRAND CLAMP',                 'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 8,    2,   5,    NULL),
(N'OSP-SUSP-CURVE', N'20231125141510000', N'OSP', N'SUSPENSION CLAMP CURVE',       N'SUSPENSION CLAMP CURVE',            N'SUSPENSION CLAMP CURVE',       'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 468,  30,  15,   NULL),
(N'OSP-SUSP-STR',   N'2023100420230047',  N'OSP', N'SUSPENSION CLAMP STRAIGHT',    N'SUSPENSION CLAMP STRAIGHT',         N'SUSPENSION CLAMP STRAIGHT',    'CONSUMABLE',      'OSP',        'PCS',  'PCS',  1, 373,  30,  15,   NULL),
(N'OSP-TENS-01',    N'2023100420230051',  N'OSP', N'TENSIONING TOOL',              N'TENSIONING TOOL',                   N'TENSIONING TOOL',              'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-TBOX-3L',    N'20240111092948000', N'OSP', N'TOOLBOX TROLLY',               N'3 LAYERS',                          N'TOOLBOX TROLLY — 3 LAYERS',    'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),
(N'OSP-TCONE-01',   N'2023100420230005',  N'OSP', N'TRAFFIC CONE',                 N'TRAFFIC CONE',                      N'TRAFFIC CONE',                 'BORROWABLE_TOOL', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,    0,   NULL, NULL),

-- SERVER (36 = 37 rows minus merged duplicate #150/#151 CSS326-24G-2S+RM)
(N'SRV-2U-DRAW',    N'20240429162538000', N'SERVER', N'2U RACK DRAWER',                         N'2U RACK DRAWER',                         N'2U RACK DRAWER',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-42U-CAB',    N'2023100420230059',  N'SERVER', N'42U INDOOR',                             N'NETWORK CABINET',                        N'42U INDOOR — NETWORK CABINET',           'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-72C-ODF',    N'2023100420230061',  N'SERVER', N'72 CORE ODF',                            N'OPTICAL DISTRIBUTION FRAME',             N'72 CORE ODF',                            'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-216C-ODF',   N'20231106161708',    N'SERVER', N'216 CORE ODF',                           N'OPTICAL DISTRIBUTION FRAME',             N'216 CORE ODF',                           'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-AOC-10G',    N'20231125154706000', N'SERVER', N'AOC MODULE 10G',                         N'AOC MODULE 10G',                         N'AOC MODULE 10G',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-AOC-25G',    N'20231125154806000', N'SERVER', N'AOC MODULE 25G',                         N'AOC MODULE 25G',                         N'AOC MODULE 25G',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 4,   1,  NULL, NULL),
(N'SRV-ARISTA-7160',N'20240913092825000', N'SERVER', N'ARISTA DCS 7160-48YC6',                  N'ARISTA DCS 7160-48YC6',                  N'ARISTA DCS 7160-48YC6',                  'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-BDCOM-OLT',  N'2023100420230068',  N'SERVER', N'BDCOM GPON OLT',                         N'BDCOM GPON OLT',                         N'BDCOM GPON OLT',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-BIDI-10G40', N'20231125154916000', N'SERVER', N'BIDI MODULE 10G 40KM',                   N'BIDI MODULE 10G 40KM',                   N'BIDI MODULE 10G 40KM',                   'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 4,   1,  NULL, NULL),
(N'SRV-CAT8-LAN',   N'20231107101910',    N'SERVER', N'CAT 8 LAN CABLE',                        N'CAT 8 LAN CABLE',                        N'CAT 8 LAN CABLE',                        'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-CCR1036-8G', N'2023100420230053',  N'SERVER', N'CCR1036-8G-2S+',                         N'MIKROTIK ROUTER',                        N'CCR1036-8G-2S+',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,  NULL, NULL),
(N'SRV-CCR1036-12G',N'2023100420230062',  N'SERVER', N'CCR1036-12G-4S',                         N'MIKROTIK ROUTER',                        N'CCR1036-12G-4S',                         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-CCR2004',    N'2023100420230052',  N'SERVER', N'CCR2004-1G-12S+2XS',                     N'MIKROTIK ROUTER',                        N'CCR2004-1G-12S+2XS',                     'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-CCR2116',    N'2023100420230056',  N'SERVER', N'CCR2116-12G-4S+',                        N'MIKROTIK ROUTER',                        N'CCR2116-12G-4S+',                        'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-CCR2216',    N'20231028163506',    N'SERVER', N'CCR2216-1G-12XS-2XQ',                    N'MIKROTIK ROUTER',                        N'CCR2216-1G-12XS-2XQ',                    'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-CRS326',     N'2023100420230066',  N'SERVER', N'CRS326-24G-2S+RM',                       N'MIKROTIK ROUTER SWITCH',                 N'CRS326-24G-2S+RM',                       'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-CRS518',     N'20231028163731',    N'SERVER', N'CRS518-16XS-2XQ-RM',                     N'MIKROTIK ROUTER SWITCH',                 N'CRS518-16XS-2XQ-RM',                     'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-CRS317',     N'2023100420230055',  N'SERVER', N'CRS 317-1G-16S+RM',                      N'MIKROTIK ROUTER SWITCH',                 N'CRS 317-1G-16S+RM',                      'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 3,   1,  NULL, NULL),
(N'SRV-CSS326',     N'2023100420230054',  N'SERVER', N'CSS326-24G-2S+RM',                       N'MIKROTIK SWITCH',                        N'CSS326-24G-2S+RM',                       'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,  NULL, N'Merged duplicate AppSheet Row ID 20231129183902000 (qty 1 + 1 = 2)'),
(N'SRV-DAC-100G',   N'20231125154840000', N'SERVER', N'DAC MODULE 100G',                        N'DAC MODULE 100G',                        N'DAC MODULE 100G',                        'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 3,   1,  NULL, NULL),
(N'SRV-DELL-01',    N'20240418110049000', N'SERVER', N'DELL SERVER',                            N'DELL SERVER',                            N'DELL SERVER',                            'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-GPON-MOD',   N'2023100420230067',  N'SERVER', N'GPON MODULE',                            N'GPON MODULE',                            N'GPON MODULE',                            'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 8,   2,  NULL, NULL),
(N'SRV-MX204',      N'20240429163438000', N'SERVER', N'JUNIPER ROUTER',                         N'MX204-HW-BASE',                          N'JUNIPER ROUTER — MX204-HW-BASE',         'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-PC-LCSC',    N'2023100420230065',  N'SERVER', N'LC-SC',                                  N'PATCH CABLE',                            N'LC-SC — PATCH CABLE',                    'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 187, 20, NULL, NULL),
(N'SRV-PC-LCSC2M',  N'20240709161633000', N'SERVER', N'LC-SC 2M',                               N'PATCH CABLE',                            N'LC-SC 2M — PATCH CABLE',                 'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 300, 20, NULL, NULL),
(N'SRV-OS-GP16W',   N'2023100420230058',  N'SERVER', N'OS-GP16W',                               N'GPON OLT',                               N'OS-GP16W — GPON OLT',                    'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-PC-CAT5',    N'2023100420230063',  N'SERVER', N'PATCH CABLE CAT5',                       N'PATCH CABLE CAT5',                       N'PATCH CABLE CAT5',                       'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-RB4011',     N'20231129184125000', N'SERVER', N'RB4011iGS+RM',                           N'MIKROTIK RB',                            N'RB4011iGS+RM',                           'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 1,   0,  NULL, NULL),
(N'SRV-SFP-AOC10',  N'2023100420230057',  N'SERVER', N'SFP+ AOC 10G CABLE',                     N'SFP+ AOC 10G CABLE',                     N'SFP+ AOC 10G CABLE',                     'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-SFP-20LR27', N'20231129184635000', N'SERVER', N'SFP-10G-20LR-27A 20KM',                  N'SFP MODULE',                             N'SFP-10G-20LR-27A 20KM',                  'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,  NULL, NULL),
(N'SRV-SFP-20LR33', N'20231129184604000', N'SERVER', N'SFP-10G-20LR-33B 20KM',                  N'SFP MODULE',                             N'SFP-10G-20LR-33B 20KM',                  'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 2,   0,  NULL, NULL),
(N'SRV-UDC3',       N'2023100420230064',  N'SERVER', N'UDC-3',                                  N'UNIFI DIRECT ATTACH COPPER',             N'UDC-3',                                  'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-VPDU',       N'20231125154554000', N'SERVER', N'VERTIV PDU',                             N'VERTIV PDU',                             N'VERTIV PDU',                             'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 3,   1,  NULL, NULL),
(N'SRV-VRACK42U',   N'20240418105854000', N'SERVER', N'VERTIV RACK 42U',                        N'VERTIV RACK 42U',                        N'VERTIV RACK 42U',                        'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-VUPS5K',     N'20231106161455',    N'SERVER', N'VERTIV UPS 5KVA - LIEBERT GXT5 ON-LINE', N'VERTIV UPS 5KVA - LIEBERT GXT5 ON-LINE', N'VERTIV UPS 5KVA - LIEBERT GXT5 ON-LINE', 'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),
(N'SRV-VUPS-BATT',  N'20231127152834000', N'SERVER', N'VERTIV UPS EXTERNAL BATTERY',            N'VERTIV UPS EXTERNAL BATTERY',            N'VERTIV UPS EXTERNAL BATTERY',            'ADMIN_INFRA', 'ADMIN_ONLY', 'PCS',  'PCS',  1, 0,   0,  NULL, NULL),

-- TAPE (11)
(N'TP-1R-REFL-BLU', N'20240208014810000', N'TAPE', N'1 ROLL REFLECTORIZED TAPE (BLUE)',  N'1 ROLL REFLECTORIZED TAPE (BLUE)',  N'1 ROLL REFLECTORIZED TAPE (BLUE)',  'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 0,  0,  3, NULL),
(N'TP-1R-REFL-GRN', N'20240208014754000', N'TAPE', N'1 ROLL REFLECTORIZED TAPE (GREEN)', N'1 ROLL REFLECTORIZED TAPE (GREEN)', N'1 ROLL REFLECTORIZED TAPE (GREEN)', 'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 0,  0,  3, NULL),
(N'TP-1R-REFL-PNK', N'20231127140239000', N'TAPE', N'1 ROLL REFLECTORIZED TAPE (PINK)',  N'1 ROLL REFLECTORIZED TAPE (PINK)',  N'1 ROLL REFLECTORIZED TAPE (PINK)',  'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 0,  0,  3, NULL),
(N'TP-3M-DBL',      N'2023100420230012',  N'TAPE', N'3M DOUBLE SIDED TAPE',              N'3M DOUBLE SIDED TAPE',              N'3M DOUBLE SIDED TAPE',              'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 72, 10, 3, NULL),
(N'TP-CAUTION',     N'20240401083935000', N'TAPE', N'CAUTION TAPE',                      N'CAUTION TAPE',                      N'CAUTION TAPE',                      'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 1,  1,  2, NULL),
(N'TP-ELEC-16X19',  N'20240409165912000', N'TAPE', N'ELECTRICAL TAPE',                   N'ELECTRICAL TAPE 16X19X16',          N'ELECTRICAL TAPE — 16X19X16',        'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 6,  10, 5, NULL),
(N'TP-PACK-BLU',    N'2023100420230074',  N'TAPE', N'PACKAGING TAPE (BLUE)',             N'PACKAGING TAPE (BLUE)',             N'PACKAGING TAPE (BLUE)',             'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 5,  2,  3, NULL),
(N'TP-PACK-GRN',    N'2023100420230075',  N'TAPE', N'PACKAGING TAPE (GREEN)',            N'PACKAGING TAPE (GREEN)',            N'PACKAGING TAPE (GREEN)',            'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 3,  2,  3, NULL),
(N'TP-PACK-PNK',    N'2023100420230076',  N'TAPE', N'PACKAGING TAPE (PINK)',             N'PACKAGING TAPE (PINK)',             N'PACKAGING TAPE (PINK)',             'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 3,  2,  3, NULL),
(N'TP-REFL-BLU',    N'20231127140047000', N'TAPE', N'REFLECTORIZED TAPE (BLUE)',         N'REFLECTORIZED TAPE (BLUE)',         N'REFLECTORIZED TAPE (BLUE)',         'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 1,  1,  3, NULL),
(N'TP-REFL-GRN',    N'20231127140159000', N'TAPE', N'REFLECTORIZED TAPE (GREEN)',        N'REFLECTORIZED TAPE (GREEN)',        N'REFLECTORIZED TAPE (GREEN)',        'CONSUMABLE', 'BOTH', 'ROLL', 'ROLL', 1, 1,  1,  3, NULL);

INSERT INTO dbo.InvItems (
    SkuCode, LegacyAppSheetRowId, CategoryId, ItemName, ItemDescription, DisplayName,
    TrackingMode, FieldScope, StockUnit, ConsumeUnit, ConversionFactor,
    ReorderLevelBase, MaxPerOrderThreshold, IsActive, Notes, CreatedBy
)
SELECT
    s.SkuCode,
    s.LegacyRowId,
    c.Id,
    s.ItemName,
    s.ItemDescription,
    s.DisplayName,
    s.TrackingMode,
    s.FieldScope,
    s.StockUnit,
    s.ConsumeUnit,
    s.ConversionFactor,
    s.ReorderLevelBase,
    s.MaxPerOrderThreshold,
    1,
    s.Notes,
    N'migration'
FROM #SeedInvItems s
INNER JOIN dbo.InvCategories c ON c.Code = s.CategoryCode
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.InvItems i
    WHERE i.SkuCode = s.SkuCode OR i.LegacyAppSheetRowId = s.LegacyRowId
);

-- Auto-link SERIALIZED_CPE / ONU items to dbo.ROUTER where model matches
UPDATE i
SET i.RouterId = r.id
FROM dbo.InvItems i
CROSS APPLY (
    SELECT TOP 1 r.id
    FROM dbo.ROUTER r
    WHERE (i.SkuCode = N'ONT-HW-8145V5' AND LOWER(r.name) LIKE N'%huawei%5v5%')
       OR (i.SkuCode = N'ONT-ZTE-F670L' AND LOWER(r.model) = N'f670l')
       OR (i.SkuCode = N'ONT-ZTE-HG260' AND LOWER(r.model) = N'hg260')
       OR (i.SkuCode = N'ONT-ZTE-HG260P' AND LOWER(r.model) = N'hg260p')
       OR (i.SkuCode = N'ONT-ZTE-SF70L' AND LOWER(r.model) = N'sf70l')
       OR (i.SkuCode = N'FTTH-UT-XP6486' AND LOWER(r.model) = N'ut-xp6486-s')
    ORDER BY r.id
) r
WHERE i.RouterId IS NULL;

-- 4. Seed Main Warehouse Opening Balances & Immutable Opening Movements
DECLARE @MainWhId INT = (SELECT Id FROM dbo.InvLocations WHERE Code = N'MAIN_WAREHOUSE');

IF @MainWhId IS NOT NULL
BEGIN
    INSERT INTO dbo.InvStockBalances (LocationId, TeamId, ItemId, QtyOnHandBase, QtyReservedBase, TotalStockInBase, LastMovementAtUtc, ModifiedAtUtc)
    SELECT
        @MainWhId,
        NULL,
        i.Id,
        CAST(s.OpeningStockInput * s.ConversionFactor AS DECIMAL(14,3)),
        0,
        CAST(s.OpeningStockInput * s.ConversionFactor AS DECIMAL(14,3)),
        CASE WHEN s.OpeningStockInput > 0 THEN SYSUTCDATETIME() ELSE NULL END,
        SYSUTCDATETIME()
    FROM #SeedInvItems s
    INNER JOIN dbo.InvItems i ON i.SkuCode = s.SkuCode
    WHERE NOT EXISTS (
        SELECT 1 FROM dbo.InvStockBalances b
        WHERE b.LocationId = @MainWhId AND b.ItemId = i.Id
    );

    INSERT INTO dbo.InvStockMovements (
        MovementUid, MovementType, ItemId, FromLocationId, ToLocationId,
        QuantityBase, QuantityInput, InputUnit, ReferenceType, ReferenceId,
        Remarks, ActorEmail, [Source], OccurredAtUtc
    )
    SELECT
        N'SEED-OPENING-' + s.LegacyRowId,
        'OPENING_BALANCE',
        i.Id,
        NULL,
        @MainWhId,
        CAST(s.OpeningStockInput * s.ConversionFactor AS DECIMAL(14,3)),
        s.OpeningStockInput,
        s.StockUnit,
        'APPSHEET_IMPORT',
        s.LegacyRowId,
        N'Initial AppSheet TST - SWITCH CBMS opening balance',
        N'migration@switchfiber.ph',
        'MIGRATION',
        SYSUTCDATETIME()
    FROM #SeedInvItems s
    INNER JOIN dbo.InvItems i ON i.SkuCode = s.SkuCode
    WHERE s.OpeningStockInput > 0
      AND NOT EXISTS (
          SELECT 1 FROM dbo.InvStockMovements m
          WHERE m.MovementUid = N'SEED-OPENING-' + s.LegacyRowId
      );
END;

DROP TABLE #SeedInvItems;

-- 5. Seed Default Material Kits
;WITH SeedKits (Code, Name, KitType, Description) AS (
    SELECT N'FTTH_STD_INSTALL', N'Standard FTTH Install Kit',    'FTTH_INSTALL',       N'Default field materials consumed on standard fiber installation' UNION ALL
    SELECT N'MODEM_SWAP_KIT',   N'Modem Replacement Kit',        'MODEM_SWAP',         N'Standard materials for ONT/modem replacement service orders' UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'Daily Team Van Restock Kit',   'DAILY_TEAM_RESTOCK', N'Standard daily warehouse issue bundle for field tech teams'
)
INSERT INTO dbo.InvMaterialKits (Code, Name, KitType, Description, IsActive)
SELECT k.Code, k.Name, k.KitType, k.Description, 1
FROM SeedKits k
WHERE NOT EXISTS (SELECT 1 FROM dbo.InvMaterialKits m WHERE m.Code = k.Code);

;WITH SeedKitItems (KitCode, ItemSku, DefaultQuantity, Unit, SortOrder) AS (
    SELECT N'FTTH_STD_INSTALL', N'FOC-1C-1KM',     CAST(50 AS DECIMAL(14,3)), 'METER', 10 UNION ALL
    SELECT N'FTTH_STD_INSTALL', N'FTTH-FCLAMP',    CAST(2  AS DECIMAL(14,3)), 'PCS',   20 UNION ALL
    SELECT N'FTTH_STD_INSTALL', N'FTTH-IOOBOX',    CAST(1  AS DECIMAL(14,3)), 'PCS',   30 UNION ALL
    SELECT N'FTTH_STD_INSTALL', N'FTTH-HBRACKET',  CAST(1  AS DECIMAL(14,3)), 'PCS',   40 UNION ALL
    SELECT N'FTTH_STD_INSTALL', N'FTTH-SUMI-SC',   CAST(2  AS DECIMAL(14,3)), 'PCS',   50 UNION ALL
    SELECT N'FTTH_STD_INSTALL', N'FTTH-PC-APCAPC', CAST(1  AS DECIMAL(14,3)), 'PCS',   60 UNION ALL

    SELECT N'MODEM_SWAP_KIT',   N'FTTH-PC-APCAPC', CAST(1  AS DECIMAL(14,3)), 'PCS',   10 UNION ALL
    SELECT N'MODEM_SWAP_KIT',   N'FTTH-SUMI-SC',   CAST(1  AS DECIMAL(14,3)), 'PCS',   20 UNION ALL

    SELECT N'DAILY_TEAM_VAN',   N'FOC-1C-1KM',     CAST(1  AS DECIMAL(14,3)), 'DRUM',  10 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-FCLAMP',    CAST(30 AS DECIMAL(14,3)), 'PCS',   20 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-IOOBOX',    CAST(15 AS DECIMAL(14,3)), 'PCS',   30 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-HBRACKET',  CAST(15 AS DECIMAL(14,3)), 'PCS',   40 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-MIDSPAN',   CAST(10 AS DECIMAL(14,3)), 'PCS',   50 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-SUMI-SC',   CAST(30 AS DECIMAL(14,3)), 'PCS',   60 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'FTTH-PC-APCAPC', CAST(15 AS DECIMAL(14,3)), 'PCS',   70 UNION ALL
    SELECT N'DAILY_TEAM_VAN',   N'CT-4X150',       CAST(1  AS DECIMAL(14,3)), 'PACK',  80
)
INSERT INTO dbo.InvMaterialKitItems (KitId, ItemId, DefaultQuantity, Unit, SortOrder)
SELECT mk.Id, i.Id, s.DefaultQuantity, s.Unit, s.SortOrder
FROM SeedKitItems s
INNER JOIN dbo.InvMaterialKits mk ON mk.Code = s.KitCode
INNER JOIN dbo.InvItems i ON i.SkuCode = s.ItemSku
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.InvMaterialKitItems ki
    WHERE ki.KitId = mk.Id AND ki.ItemId = i.Id
);
