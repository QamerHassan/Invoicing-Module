using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RizvizInvoicing.Application.DTOs;
using RizvizInvoicing.Application.Interfaces;
using RizvizInvoicing.Infrastructure.Persistence;

namespace RizvizInvoicing.Infrastructure.Services;

public class ProfileInvoicingService : IProfileInvoicingService
{
    private readonly InvoicingDbContext _db;

    public ProfileInvoicingService(InvoicingDbContext db)
    {
        _db = db;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime CachedAt, List<ProfileInvoiceProcessedProfileDto> Data)> _processedProfilesCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime CachedAt, ProfileInvoiceUnprocessedResult Data)> _unprocessedInvoicesCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime CachedAt, bool IsFinalized)> _finalizedMonthsCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int OwnerCode, string Month), (DateTime CachedAt, decimal TotalInvoice)> _paymentReportFallbackTotalsCache = new();

    private static DateTime _lookupCacheExpiry = DateTime.MinValue;
    private static Dictionary<int, string>? _cachedStacks;
    private static Dictionary<int, string>? _cachedChargibility;
    private static string? _cachedForeignBranchName;
    private static Dictionary<int, (string Name, string ProfileType, int ParentCode, int ResolvedGrp, string ResolvedGrpName)>? _cachedOwners;
    private static readonly SemaphoreSlim _lookupLock = new SemaphoreSlim(1, 1);

    public static void InvalidateProcessedProfilesCache()
    {
        _processedProfilesCache.Clear();
        _unprocessedInvoicesCache.Clear();
        _finalizedMonthsCache.Clear();
        _paymentReportFallbackTotalsCache.Clear();
    }

    private async Task EnsureProfileLookupsCachedAsync(DbConnection conn, CancellationToken ct)
    {
        if (_lookupCacheExpiry > DateTime.UtcNow && _cachedStacks != null && _cachedOwners != null)
            return;

        await _lookupLock.WaitAsync(ct);
        try
        {
            if (_lookupCacheExpiry > DateTime.UtcNow && _cachedStacks != null && _cachedOwners != null)
                return;

            var stacks = new Dictionary<int, string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT stack_code, stack_name FROM setups.Stacks";
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    if (!rdr.IsDBNull(0))
                        stacks[rdr.GetInt32(0)] = rdr.IsDBNull(1) ? "" : rdr.GetString(1).Trim();
                }
            }
            _cachedStacks = stacks;

            var charg = new Dictionary<int, string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT charg_type_code, resource_nature FROM setups.Chargibility WHERE charg_type_code IS NOT NULL AND resource_nature IS NOT NULL";
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    charg[rdr.GetInt32(0)] = rdr.GetString(1).Trim();
                }
            }
            _cachedChargibility = charg;

            string branchName = "Foreign Branch";
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT branch_name FROM dbo.Company_branches WHERE branch_code = 5";
                var obj = await cmd.ExecuteScalarAsync(ct);
                if (obj != null && obj != DBNull.Value)
                    branchName = obj.ToString()?.Trim() ?? "Foreign Branch";
            }
            _cachedForeignBranchName = branchName;

            var owners = new Dictionary<int, (string Name, string ProfileType, int ParentCode, int ResolvedGrp, string ResolvedGrpName)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT po.PrfOwn_code, po.profile_name, ISNULL(po.Profile_type, '') AS profile_type,
                           ISNULL(po.ParentProfile_code, 0) AS parent_code,
                           ISNULL(parent.PrfOwn_code, 0)   AS resolved_grp,
                           ISNULL(parent.profile_name, '')  AS resolved_grp_name
                    FROM prof.Profile_Owners po
                    LEFT JOIN prof.Profile_Owners parent ON parent.PrfOwn_code = po.ParentProfile_code";
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                while (await rdr.ReadAsync(ct))
                {
                    int c = rdr.GetInt32(0);
                    string name = rdr.IsDBNull(1) ? "" : rdr.GetString(1).Trim();
                    string pType = rdr.IsDBNull(2) ? "" : rdr.GetString(2).Trim().ToUpperInvariant();
                    int pCode = rdr.GetInt32(3);
                    int resGrp = rdr.GetInt32(4);
                    string resName = rdr.IsDBNull(5) ? "" : rdr.GetString(5).Trim();
                    owners[c] = (name, pType, pCode, resGrp, resName);
                }
            }
            _cachedOwners = owners;

            _lookupCacheExpiry = DateTime.UtcNow.AddMinutes(30);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"EnsureProfileLookupsCachedAsync warning: {ex.Message}");
        }
        finally
        {
            _lookupLock.Release();
        }
    }

    public async Task<ProfileInvoiceDryRunResult> CalculateDryRunAsync(
        int groupOwnerCode, string monthYear, bool bypassDuplicateGuard = false, CancellationToken ct = default)
    {
        var cleanMonth = monthYear.Trim().Replace("-", "").ToUpperInvariant();
        var result = new ProfileInvoiceDryRunResult
        {
            GroupOwnerCode = groupOwnerCode,
            MonthYear = cleanMonth
        };

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        // 1. Resolve Profile Group Owner Name
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT profile_name FROM prof.Profile_Owners WHERE PrfOwn_code = @p";
            cmd.Parameters.Add(new SqlParameter("@p", groupOwnerCode));
            var nameObj = await cmd.ExecuteScalarAsync(ct);
            result.GroupOwnerName = nameObj?.ToString()?.Trim() ?? $"Owner #{groupOwnerCode}";
        }

        // 2. Duplicate Run Safeguard (matches legacy line 16363-16383)
        if (!bypassDuplicateGuard)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*) 
                FROM dbo.Profile_invoicing 
                WHERE prfgrp_own_code = @grp 
                  AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
            cmd.Parameters.Add(new SqlParameter("@grp", groupOwnerCode));
            cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));
            var countObj = await cmd.ExecuteScalarAsync(ct);
            int existingCount = Convert.ToInt32(countObj ?? 0);
            if (existingCount > 0)
            {
                result.AlreadyExists = true;
                result.WarningMessage = $"Invoices already exist for this Profile Group Owner and Month ({result.MonthYear}). Duplicate generation stopped.";
                // Match PB legacy behavior: immediate RETURN, stop generation, produce 0 rows
                return result;
            }
        }


        // 3. Resolve Exchange Rate (matches legacy line 16549-16557: SELECT TOP 1 rate FROM setups.exchange_rate ORDER BY ExchangeRateCode_code ASC)
        decimal exchRate = 0m;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT TOP 1 rate FROM setups.exchange_rate ORDER BY ExchangeRateCode_code ASC";
            var rateObj = await cmd.ExecuteScalarAsync(ct);
            if (rateObj != null && rateObj != DBNull.Value)
            {
                exchRate = Convert.ToDecimal(rateObj);
            }
        }
        result.ExchangeRate = exchRate;

        // 4. Resolve Child Owners (matches legacy cur_child_owners cursor lines 16397-16440)
        var allOwners = new List<int> { groupOwnerCode };
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PrfOwn_code FROM prof.Profile_Owners WHERE ParentProfile_code = @grp";
            cmd.Parameters.Add(new SqlParameter("@grp", groupOwnerCode));
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int childCode = reader.GetInt32(0);
                if (childCode != groupOwnerCode && !allOwners.Contains(childCode))
                {
                    allOwners.Add(childCode);
                }
            }
        }
        result.OwnerCodes = allOwners;
        result.ChildOwnersCount = allOwners.Count - 1;

        // 5. Lookups for friendly names
        var profileNames = new Dictionary<int, string>();
        var entityNames = new Dictionary<decimal, string>();
        var projectNames = new Dictionary<int, string>();
        var vendorNames = new Dictionary<int, string>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PrfOwn_code, profile_name FROM prof.Profile_Owners";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                profileNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT entity_code, Full_name FROM hrms.entity";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entityNames[reader.GetDecimal(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        var projectStacks = new Dictionary<int, string>();
        var projectBranches = new Dictionary<int, int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT p.project_Code, p.Proj_name, ISNULL(st.stack_name, ''), ISNULL(p.branch_code, 0)
                FROM mkt.Projects p
                LEFT JOIN setups.Stacks st ON st.stack_code = p.stack_cde";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int pCode = reader.GetInt32(0);
                projectNames[pCode] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
                projectStacks[pCode] = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                projectBranches[pCode] = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Vend_code, Vend_name FROM setups.vendors";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                vendorNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        // 6. Execute 4-Source Merge
        var excludedChargeTypes = new HashSet<int> { 18, 19, 20, 21, 22, 23, 24, 12, 14, 13 };
        var rows = new List<ProfileInvoiceRowDto>();

        int compCount = 0;
        int intCount = 0;
        int reccCount = 0;
        int mktCount = 0;

        foreach (var curOwner in allOwners)
        {
            // 4.a Company Invoicing Baseline (legacy lines 16458-16540)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT cmp_invoice_seq_code, invoice_to, entity_code, invoice_month, charge_percent,
                           total_income_pkr, charged_amt_pkr, charged_amt_usd, status, exchange_rate_code,
                           remarks, Arrears, share_amount, shortcode, ccy, invoice_from, prfown_code,
                           resource_type, project_code, secondary_dev_code, total_usd_cost, invoice_number,
                           exchange_rate, charg_type_code, support_status, interview_code, interview_seq_code
                    FROM dbo.company_invoicing
                    WHERE prfown_code = @own 
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                cmd.Parameters.Add(new SqlParameter("@own", curOwner));
                cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    int? chgType = reader.IsDBNull(23) ? null : Convert.ToInt32(reader.GetValue(23));
                    if (chgType.HasValue && excludedChargeTypes.Contains(chgType.Value))
                    {
                        continue;
                    }

                    decimal? entCode = reader.IsDBNull(2) ? null : reader.GetDecimal(2);
                    int? prjCode = reader.IsDBNull(18) ? null : reader.GetInt32(18);
                    int? secDev = reader.IsDBNull(19) ? null : reader.GetInt32(19);
                    int invTo = reader.IsDBNull(1) ? 1 : reader.GetInt32(1);

                    var row = new ProfileInvoiceRowDto
                    {
                        EntityCode = entCode,
                        EntityName = entCode.HasValue && entityNames.TryGetValue(entCode.Value, out var ename) ? ename : "—",
                        InvoiceTo = invTo,
                        InvoiceToName = vendorNames.TryGetValue(invTo, out var vname) ? vname : "—",
                        InvoiceMonth = result.MonthYear,
                        ChargePercent = reader.IsDBNull(4) ? null : reader.GetDecimal(4),
                        TotalIncomePkr = reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                        ChargedAmtPkr = reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                        ChargedAmtUsd = reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                        Status = reader.IsDBNull(8) ? null : reader.GetString(8).Trim(),
                        ExchangeRateCode = reader.IsDBNull(9) ? null : reader.GetInt32(9),
                        Remarks = reader.IsDBNull(10) ? null : reader.GetString(10).Trim(),
                        Arrears = reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                        ShareAmount = reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                        Shortcode = reader.IsDBNull(13) ? null : reader.GetString(13).Trim(),
                        Ccy = reader.IsDBNull(14) ? null : reader.GetInt32(14),
                        InvoiceFrom = reader.IsDBNull(15) ? null : reader.GetInt32(15),
                        PrfownCode = curOwner,
                        ProfileOwnerName = profileNames.TryGetValue(curOwner, out var pname) ? pname : "—",
                        PrfgrpOwnCode = groupOwnerCode,
                        GroupOwnerName = result.GroupOwnerName,
                        ResourceType = reader.IsDBNull(17) ? null : reader.GetString(17).Trim(),
                        ProjectCode = prjCode,
                        ProjectName = prjCode.HasValue && projectNames.TryGetValue(prjCode.Value, out var prjName) ? prjName : "—",
                        Stack = prjCode.HasValue && projectStacks.TryGetValue(prjCode.Value, out var stkComp) ? stkComp : "",
                        BranchCode = prjCode.HasValue && projectBranches.TryGetValue(prjCode.Value, out var bComp) ? bComp : 0,
                        IsForeign = prjCode.HasValue && projectBranches.TryGetValue(prjCode.Value, out var bCompF) && bCompF == ForeignBranchCode,
                        SecondaryDevCode = secDev,
                        SecondaryDevName = secDev.HasValue && entityNames.TryGetValue(secDev.Value, out var sname) ? sname : "—",
                        TotalUsdCost = reader.IsDBNull(20) ? null : Convert.ToInt32(reader.GetValue(20)),
                        InvoiceNumber = reader.IsDBNull(21) ? null : reader.GetString(21).Trim(),
                        ExchangeRate = reader.IsDBNull(22) ? null : reader.GetDecimal(22),
                        ChargTypeCode = chgType,
                        SupportStatus = reader.IsDBNull(24) ? null : reader.GetString(24).Trim(),
                        InterviewCode = reader.IsDBNull(25) ? null : reader.GetInt32(25),
                        InterviewSeqCode = reader.IsDBNull(26) ? null : reader.GetInt32(26),
                        // SQL confirmed from PB DW dw_comp_inv_check → d_add_profile_company_invoicing.srd
                        Source = "Company Invoicing"
                    };

                    rows.Add(row);

                    compCount++;
                }
            }

            // 4.b Interviews (legacy lines 16565-16718)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT entity_code, charg_type_code, paid_amount, currency_code, invoice_to,
                           interview_code, interview_seq_code
                    FROM mkt.profile_int_invoicing
                    WHERE prfown_code = @own 
                      AND REPLACE(RTRIM(month_year), '-', '') = @m";
                cmd.Parameters.Add(new SqlParameter("@own", curOwner));
                cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    decimal eCode = reader.IsDBNull(0) ? 0m : reader.GetDecimal(0);
                    int chgCode = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    decimal amt = reader.IsDBNull(2) ? 0m : reader.GetDecimal(2);
                    int ccy = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                    int vend = reader.IsDBNull(4) ? 1 : reader.GetInt32(4);
                    int intCode = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                    int intSeq = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);

                    decimal usdCost = 0m;
                    if (ccy == 1 && exchRate > 0)
                    {
                        usdCost = Math.Round(amt / exchRate, 0, MidpointRounding.AwayFromZero);
                    }
                    else if (ccy == 2)
                    {
                        usdCost = amt;
                    }

                    // Matching rule: entity_code + charg_type_code + interview_seq_code
                    var existing = rows.FirstOrDefault(r =>
                        (r.EntityCode ?? 0m) == eCode &&
                        (r.ChargTypeCode ?? 0) == chgCode &&
                        (r.InterviewSeqCode ?? 0) == intSeq);

                    if (existing == null)
                    {
                        var row = new ProfileInvoiceRowDto
                        {
                            InterviewCode = intCode,
                            InterviewSeqCode = intSeq,
                            EntityCode = eCode,
                            EntityName = entityNames.TryGetValue(eCode, out var ename) ? ename : "—",
                            ChargTypeCode = chgCode,
                            ResourceType = "IT",
                            TotalIncomePkr = amt,
                            TotalUsdCost = (int)usdCost,
                            ShareAmount = 0m,
                            ExchangeRate = exchRate,
                            ChargedAmtUsd = usdCost,
                            Ccy = ccy,
                            InvoiceTo = vend,
                            InvoiceToName = vendorNames.TryGetValue(vend, out var vname) ? vname : "—",
                            PrfownCode = curOwner,
                            ProfileOwnerName = profileNames.TryGetValue(curOwner, out var pname) ? pname : "—",
                            PrfgrpOwnCode = groupOwnerCode,
                            GroupOwnerName = result.GroupOwnerName,
                            InvoiceMonth = result.MonthYear,
                            Source = "Interviews"
                        };
                        rows.Add(row);
                        intCount++;
                    }
                }
            }

            // 4.c Recurring Projects (legacy lines 16723-16885)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT entity_code, charg_type_code, project_code, amount, currency_code,
                           resource_type, invoice_to, interview_code
                    FROM mkt.prof_int_proj_invoicing
                    WHERE Prfown_code = @own 
                      AND REPLACE(RTRIM(month_year), '-', '') = @m";
                cmd.Parameters.Add(new SqlParameter("@own", curOwner));
                cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    decimal eCode = reader.IsDBNull(0) ? 0m : reader.GetDecimal(0);
                    int chgCode = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    int prjCode = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    decimal amt = reader.IsDBNull(3) ? 0m : reader.GetDecimal(3);
                    int ccy = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                    string resType = reader.IsDBNull(5) ? string.Empty : reader.GetString(5).Trim().ToUpperInvariant();
                    int vend = reader.IsDBNull(6) ? 1 : reader.GetInt32(6);
                    int? intCode = reader.IsDBNull(7) ? null : reader.GetInt32(7);

                    decimal usdCost = 0m;
                    if (ccy == 1 && exchRate > 0)
                    {
                        usdCost = Math.Round(amt / exchRate, 0, MidpointRounding.AwayFromZero);
                    }
                    else if (ccy == 2)
                    {
                        usdCost = amt;
                    }

                    // Matching rule: entity_code + charg_type_code + project_code
                    var existing = rows.FirstOrDefault(r =>
                        (r.EntityCode ?? 0m) == eCode &&
                        (r.ChargTypeCode ?? 0) == chgCode &&
                        (r.ProjectCode ?? 0) == prjCode);

                    if (existing == null)
                    {
                        var row = new ProfileInvoiceRowDto
                        {
                            InterviewCode = intCode,
                            EntityCode = eCode,
                            EntityName = entityNames.TryGetValue(eCode, out var ename) ? ename : "—",
                            ChargTypeCode = chgCode,
                            ProjectCode = prjCode,
                            ProjectName = projectNames.TryGetValue(prjCode, out var pName) ? pName : "—",
                            Stack = projectStacks.TryGetValue(prjCode, out var stkRec) ? stkRec : "",
                            BranchCode = projectBranches.TryGetValue(prjCode, out var bRec) ? bRec : 0,
                            IsForeign = projectBranches.TryGetValue(prjCode, out var bRecF) && bRecF == ForeignBranchCode,
                            ResourceType = resType,
                            TotalIncomePkr = amt,
                            TotalUsdCost = (int)usdCost,
                            ShareAmount = 0m,
                            ExchangeRate = exchRate,
                            ChargedAmtUsd = usdCost,
                            Ccy = ccy,
                            InvoiceTo = vend,
                            InvoiceToName = vendorNames.TryGetValue(vend, out var vname) ? vname : "—",
                            PrfownCode = curOwner,
                            ProfileOwnerName = profileNames.TryGetValue(curOwner, out var pname) ? pname : "—",
                            PrfgrpOwnCode = groupOwnerCode,
                            GroupOwnerName = result.GroupOwnerName,
                            InvoiceMonth = result.MonthYear,
                            Source = "Recurring Projects"
                        };
                        rows.Add(row);
                        reccCount++;
                    }
                }
            }

            // 4.d Marketing Charges (legacy lines 16898-17042)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT entity_code, charg_type_code, amount, currency_code, invoice_to, active
                    FROM mkt.marketing_chargs
                    WHERE prfown_code = @own";
                cmd.Parameters.Add(new SqlParameter("@own", curOwner));

                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    string active = reader.IsDBNull(5) ? string.Empty : reader.GetString(5).Trim().ToUpperInvariant();
                    if (active != "Y")
                    {
                        continue;
                    }

                    decimal eCode = reader.IsDBNull(0) ? 0m : reader.GetDecimal(0);
                    int chgCode = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    decimal amt = reader.IsDBNull(2) ? 0m : reader.GetDecimal(2);
                    int ccy = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                    int vend = reader.IsDBNull(4) ? 1 : reader.GetInt32(4);

                    decimal usdCost = 0m;
                    if (ccy == 1 && exchRate > 0)
                    {
                        usdCost = Math.Round(amt / exchRate, 0, MidpointRounding.AwayFromZero);
                    }
                    else if (ccy == 2)
                    {
                        usdCost = amt;
                    }

                    // Matching rule: prfown_code + entity_code + charg_type_code + resource_type == 'MK'
                    var existing = rows.FirstOrDefault(r =>
                        (r.PrfownCode ?? 0) == curOwner &&
                        (r.EntityCode ?? 0m) == eCode &&
                        (r.ChargTypeCode ?? 0) == chgCode &&
                        r.ResourceType == "MK");

                    if (existing == null)
                    {
                        var row = new ProfileInvoiceRowDto
                        {
                            EntityCode = eCode,
                            EntityName = entityNames.TryGetValue(eCode, out var ename) ? ename : "—",
                            ChargTypeCode = chgCode,
                            ResourceType = "MK",
                            TotalIncomePkr = amt,
                            TotalUsdCost = (int)usdCost,
                            ShareAmount = 0m,
                            ExchangeRate = exchRate,
                            ChargedAmtUsd = usdCost,
                            Ccy = ccy,
                            InvoiceTo = vend,
                            InvoiceToName = vendorNames.TryGetValue(vend, out var vname) ? vname : "—",
                            PrfownCode = curOwner,
                            ProfileOwnerName = profileNames.TryGetValue(curOwner, out var pname) ? pname : "—",
                            PrfgrpOwnCode = groupOwnerCode,
                            GroupOwnerName = result.GroupOwnerName,
                            InvoiceMonth = result.MonthYear,
                            Source = "Marketing Charges"
                        };
                        rows.Add(row);
                        mktCount++;
                    }
                }
            }
        }

        result.CountsBySource["Company Invoicing"] = compCount;
        result.CountsBySource["Interviews"] = intCount;
        result.CountsBySource["Recurring Projects"] = reccCount;
        result.CountsBySource["Marketing Charges"] = mktCount;
        result.CountsBySource["Total"] = rows.Count;

        // Resolve executive status from mkt.Projects.profile_type='E' or prof.Profile_Owners.Profile_type='E'
        var projectProfileTypes = new Dictionary<int, string>();
        var ownerProfileTypes = new Dictionary<int, string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT project_code, ISNULL(profile_type, '') FROM mkt.Projects";
            using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                projectProfileTypes[rdr.GetInt32(0)] = rdr.GetString(1).Trim().ToUpperInvariant();
            }
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PrfOwn_code, ISNULL(Profile_type, '') FROM prof.Profile_Owners";
            using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                ownerProfileTypes[rdr.GetInt32(0)] = rdr.GetString(1).Trim().ToUpperInvariant();
            }
        }

        foreach (var r in rows)
        {
            bool isExec = (r.ProjectCode.HasValue && projectProfileTypes.TryGetValue(r.ProjectCode.Value, out var pt) && pt == "E")
                       || (r.PrfownCode.HasValue && ownerProfileTypes.TryGetValue(r.PrfownCode.Value, out var ot) && ot == "E");
            r.IsExecutive = isExec;
            bool isDefaultUnchecked = string.Equals(r.ResourceType, "JH", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.ResourceType, "SP", StringComparison.OrdinalIgnoreCase);
            r.IsIncluded = !isDefaultUnchecked; // JH and SP default unchecked; others default checked
        }

        // Use total_usd_cost (PB's "Total Cost" measure) — NOT charged_amt_usd.
        // This aligns dry-run with compare-mode and with the PB cb_8 source.
        // Sort matching PB legacy sort order (w_invoicing_generation lines 13149, 14191, 15237):
        // "prfown_code A, project_code A, interview_code A, charg_type_code A"
        rows = rows
            .OrderBy(r => r.PrfownCode ?? 0)
            .ThenBy(r => r.ProjectCode ?? 0)
            .ThenBy(r => r.InterviewCode ?? 0)
            .ThenBy(r => r.ChargTypeCode ?? 0)
            .ToList();

        await PopulateServiceHeadNamesAsync(conn, rows, ct);

        result.Rows = rows;
        // TotalUsdSum: Matches PowerBuilder's Total Inv. Amount = SUM(charged_amt_usd) = $25,776.00
        result.TotalUsdSum = Math.Round(rows.Sum(r => r.ChargedAmtUsd ?? 0m), 2, MidpointRounding.AwayFromZero);
        // TotalUsdCostSum: Matches PowerBuilder's $ Equivalent = SUM(total_usd_cost) = $21,180.00
        result.TotalUsdCostSum = Math.Round(rows.Sum(r => (decimal)(r.TotalUsdCost ?? 0)), 2, MidpointRounding.AwayFromZero);
        // TotalShareAmountSum: Matches PowerBuilder's Rizviz Share Amount = SUM(share_amount) = $4,596.00
        result.TotalShareAmountSum = Math.Round(rows.Sum(r => r.ShareAmount ?? 0m), 2, MidpointRounding.AwayFromZero);
        // TotalArrearsSum: Matches PowerBuilder's Arrears = SUM(Arrears) = $0.00
        result.TotalArrearsSum = Math.Round(rows.Sum(r => r.Arrears ?? 0m), 2, MidpointRounding.AwayFromZero);
        // TotalPkrSum: Matches PowerBuilder's Project Cost PKR = SUM(total_income_pkr) = Rs 4,234,549
        result.TotalPkrSum = Math.Round(rows.Sum(r => r.TotalIncomePkr ?? 0m), 2, MidpointRounding.AwayFromZero);

        return result;
    }

    // -------------------------------------------------------------------------
    // STAGE 2: Save / Post
    // -------------------------------------------------------------------------

    /// <inheritdoc/>
    public async Task<ProfileInvoiceSaveResult> SaveAsync(
        ProfileInvoiceSaveRequest request,
        CancellationToken ct = default)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (request.GroupOwnerCode <= 0)
            throw new ArgumentException("Valid GroupOwnerCode required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.MonthYear))
            throw new ArgumentException("MonthYear required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.InsertedBy))
            throw new ArgumentException("InsertedBy required.", nameof(request));

        var monthYear = request.MonthYear.Trim().ToUpperInvariant();

        // ── Step 1: Server-side recalculate (dry-run, no bypass of duplicate guard) ──
        // NOTE: we call the internal core directly so we bypass the duplicate guard
        // (the guard is for the UI "Calculate" path; here we need the rows even if
        // they haven't been posted yet — the real guard is the unique index / applock).
        var dryRun = await CalculateDryRunAsync_Internal(request.GroupOwnerCode, monthYear, ct);

        var saveResult = new ProfileInvoiceSaveResult
        {
            GroupOwnerCode = request.GroupOwnerCode,
            GroupOwnerName = dryRun.GroupOwnerName,
            MonthYear = monthYear,
        };

        if (dryRun.Rows.Count == 0)
        {
            saveResult.Success = false;
            saveResult.ErrorMessage = "No rows calculated for this Group Owner and Month. Nothing to save.";
            return saveResult;
        }

        var conn = _db.Database.GetDbConnection() as SqlConnection
            ?? throw new InvalidOperationException("Expected SqlConnection.");

        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        // ── Step 2: Transaction + applock ──────────────────────────────────────
        using var tx = (SqlTransaction)await conn.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, ct);

        try
        {
            // Acquire advisory lock: prevents two simultaneous saves for the same
            // GroupOwner+Month from both succeeding.
            var lockName = $"ProfileInvoice_{request.GroupOwnerCode}_{monthYear}";
            await AcquireApplockAsync(conn, tx, lockName, ct);

            // ── Step 3: Hard duplicate check (inside transaction after applock) ──
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM dbo.Profile_invoicing
                    WHERE prfgrp_own_code = @grp 
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                cmd.Parameters.Add(new SqlParameter("@grp", request.GroupOwnerCode));
                cmd.Parameters.Add(new SqlParameter("@m", monthYear.Replace("-", "")));
                var cnt = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
                if (cnt > 0)
                {
                    if (!request.ForceRecalculate)
                    {
                        await tx.RollbackAsync(ct);
                        saveResult.Success = false;
                        saveResult.ErrorMessage =
                            $"Invoices already exist for Group Owner {request.GroupOwnerCode} / {monthYear} ({cnt} rows). Save is blocked.";
                        return saveResult;
                    }

                    // ForceRecalculate = true: delete existing rows first (PB "Fresh Calculation")
                    using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = tx;
                    delCmd.CommandText = @"
                        DELETE FROM dbo.Profile_invoicing
                        WHERE prfgrp_own_code = @grp
                          AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                    delCmd.Parameters.Add(new SqlParameter("@grp", request.GroupOwnerCode));
                    delCmd.Parameters.Add(new SqlParameter("@m", monthYear.Replace("-", "")));
                    await delCmd.ExecuteNonQueryAsync(ct);
                }
            }

            // ── Step 4: Insert all rows, obtaining a fresh PCOM code per row ──
            var prjCodes = dryRun.Rows
                .Where(r => r.ProjectCode.HasValue && r.ProjectCode.Value > 0)
                .Select(r => r.ProjectCode!.Value)
                .Distinct()
                .ToList();
            var prjRates = new Dictionary<int, decimal>();
            if (prjCodes.Count > 0)
            {
                using var cmdRate = conn.CreateCommand();
                cmdRate.Transaction = tx;
                cmdRate.CommandText = $"SELECT project_code, ISNULL(proj_rate, 0) FROM mkt.Projects WHERE project_code IN ({string.Join(",", prjCodes)})";
                using var rdrRate = await cmdRate.ExecuteReaderAsync(ct);
                while (await rdrRate.ReadAsync(ct))
                {
                    prjRates[rdrRate.GetInt32(0)] = Convert.ToDecimal(rdrRate.GetValue(1));
                }
            }

            var now = DateTime.UtcNow;
            var savedRows = new List<ProfileInvoiceSavedRowDto>(dryRun.Rows.Count);
            long firstPcom = 0, lastPcom = 0;

            // Self-healing: Ensure NumberControl.LastNo is at least MAX(cmp_prof_invoice_code)
            using (var syncCmd = conn.CreateCommand())
            {
                syncCmd.Transaction = tx;
                syncCmd.CommandText = @"
                    UPDATE NumberControl
                    SET LastNo = (SELECT ISNULL(MAX(cmp_prof_invoice_code), 0) FROM dbo.Profile_invoicing)
                    WHERE StageName = 'PCOM' AND LastNo < (SELECT ISNULL(MAX(cmp_prof_invoice_code), 0) FROM dbo.Profile_invoicing)";
                await syncCmd.ExecuteNonQueryAsync(ct);
            }

            foreach (var row in dryRun.Rows)
            {
                // Allocate sequence number via stored proc (its own internal tran+rowlock)
                long pcomCode = await GetNextPcomAsync(conn, tx, ct);

                if (firstPcom == 0) firstPcom = pcomCode;
                lastPcom = pcomCode;

                int? initialApplied = null;
                int? initialActual = null;
                if (string.Equals(row.ResourceType, "JH", StringComparison.OrdinalIgnoreCase) &&
                    row.ProjectCode.HasValue && prjRates.TryGetValue(row.ProjectCode.Value, out var pRate) && pRate > 0)
                {
                    initialApplied = (int)Math.Round(pRate);
                    initialActual = (int)Math.Round(pRate);
                }

                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = @"
                    INSERT INTO dbo.Profile_invoicing
                    (
                        cmp_prof_invoice_code, entity_code, invoice_to, invoice_month,
                        charge_percent, total_income_pkr, charged_amt_pkr, charged_amt_usd,
                        exchange_rate_code, status, remarks,
                        insert_by, insert_time, posted_dt,
                        Arrears, shortcode, share_amount, ccy, invoice_from,
                        prfown_code, prfgrp_own_code, resource_type,
                        project_code, secondary_dev_code, total_usd_cost,
                        invoice_number, exchange_rate, charg_type_code,
                        support_status, interview_code, interview_seq_code,
                        month_days, pro_rate_days, is_included,
                        to_be_discussed, is_processed,
                        applied_charges, actual_charges
                    )
                    VALUES
                    (
                        @pcom, @entity, @invTo, @month,
                        @chgPct, @pkr, @chgPkr, @usd,
                        @exRateCode, 'P', @remarks,
                        @insertBy, @insertTime, @postedDt,
                        @arrears, @shortcode, @share, @ccy, @invFrom,
                        @prfown, @prfgrp, @resType,
                        @prjCode, @secDev, @totalUsd,
                        @invNum, @exRate, @chgType,
                        @suppSts, @intCode, @intSeq,
                        @monthDays, @proRateDays, @isIncluded,
                        0, 0,
                        @appliedCharges, @actualCharges
                    )";

                insert.Parameters.Add(Param("@pcom",       pcomCode));
                insert.Parameters.Add(ParamOrNull("@entity",      row.EntityCode));
                insert.Parameters.Add(Param("@invTo",      (object?)row.InvoiceTo ?? DBNull.Value));
                insert.Parameters.Add(Param("@month",      monthYear));
                insert.Parameters.Add(ParamOrNull("@chgPct",      row.ChargePercent));
                insert.Parameters.Add(ParamOrNull("@pkr",         row.TotalIncomePkr));
                insert.Parameters.Add(ParamOrNull("@chgPkr",      row.ChargedAmtPkr));
                insert.Parameters.Add(ParamOrNull("@usd",         row.ChargedAmtUsd));
                insert.Parameters.Add(ParamOrNull("@exRateCode",  row.ExchangeRateCode));
                insert.Parameters.Add(ParamOrNull("@remarks",     row.Remarks, 300));
                insert.Parameters.Add(Param("@insertBy",   request.InsertedBy.Length > 20 ? request.InsertedBy.Substring(0, 20) : request.InsertedBy));
                insert.Parameters.Add(Param("@insertTime", now));
                insert.Parameters.Add(Param("@postedDt",  now));
                insert.Parameters.Add(ParamOrNull("@arrears",     row.Arrears));
                insert.Parameters.Add(ParamOrNull("@shortcode",   row.Shortcode, 30));
                insert.Parameters.Add(ParamOrNull("@share",       row.ShareAmount));
                insert.Parameters.Add(ParamOrNull("@ccy",         row.Ccy));
                insert.Parameters.Add(ParamOrNull("@invFrom",     row.InvoiceFrom));
                insert.Parameters.Add(ParamOrNull("@prfown",      row.PrfownCode));
                insert.Parameters.Add(Param("@prfgrp",     request.GroupOwnerCode));
                insert.Parameters.Add(ParamOrNull("@resType",     row.ResourceType, 2));
                insert.Parameters.Add(ParamOrNull("@prjCode",     row.ProjectCode));
                insert.Parameters.Add(ParamOrNull("@secDev",      row.SecondaryDevCode));
                insert.Parameters.Add(ParamOrNull("@totalUsd",    row.TotalUsdCost));
                insert.Parameters.Add(ParamOrNull("@invNum",      row.InvoiceNumber, 10));
                insert.Parameters.Add(ParamOrNull("@exRate",      row.ExchangeRate));
                insert.Parameters.Add(ParamOrNull("@chgType",     row.ChargTypeCode));
                insert.Parameters.Add(ParamOrNull("@suppSts",     row.SupportStatus, 2));
                insert.Parameters.Add(ParamOrNull("@intCode",     row.InterviewCode));
                insert.Parameters.Add(ParamOrNull("@intSeq",      row.InterviewSeqCode));
                insert.Parameters.Add(ParamOrNull("@monthDays",   row.MonthDays));
                insert.Parameters.Add(ParamOrNull("@proRateDays", row.ProRateDays));
                insert.Parameters.Add(Param("@isIncluded",        row.IsIncluded ? 1 : 0));
                insert.Parameters.Add(ParamOrNull("@appliedCharges", initialApplied));
                insert.Parameters.Add(ParamOrNull("@actualCharges",  initialActual));

                await insert.ExecuteNonQueryAsync(ct);

                savedRows.Add(new ProfileInvoiceSavedRowDto
                {
                    CmpProfInvoiceCode = pcomCode,
                    EntityCode         = row.EntityCode,
                    EntityName         = row.EntityName,
                    PrfownCode         = row.PrfownCode,
                    ProfileOwnerName   = row.ProfileOwnerName,
                    ChargTypeCode      = row.ChargTypeCode,
                    ResourceType       = row.ResourceType,
                    TotalIncomePkr     = row.TotalIncomePkr,
                    ChargedAmtUsd      = row.ChargedAmtUsd,
                    ExchangeRate       = row.ExchangeRate,
                    Source             = row.Source,
                    IsIncluded         = row.IsIncluded,
                    IsExecutive        = row.IsExecutive
                });
            }

            await tx.CommitAsync(ct);

            // Invalidate server cache so processed / invoice lists reflect newly saved data immediately
            InvalidateProcessedProfilesCache();

            saveResult.Success       = true;
            saveResult.RowsInserted  = savedRows.Count;
            saveResult.FirstPcomCode = firstPcom;
            saveResult.LastPcomCode  = lastPcom;
            saveResult.TotalUsdSum   = Math.Round(savedRows.Sum(r => r.ChargedAmtUsd ?? 0m), 2, MidpointRounding.AwayFromZero);
            saveResult.TotalPkrSum   = Math.Round(savedRows.Sum(r => r.TotalIncomePkr ?? 0m), 2, MidpointRounding.AwayFromZero);
            saveResult.SavedRows     = savedRows;
            return saveResult;
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { /* already rolled back */ }
            saveResult.Success      = false;
            saveResult.ErrorMessage = $"Save failed and was rolled back. Detail: {ex.Message}";
            return saveResult;
        }
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Internal dry-run that SKIPS the AlreadyExists guard, so SaveAsync can
    /// recalculate rows even when no rows exist yet in Profile_invoicing.
    /// The duplicate check in SaveAsync is done separately inside the transaction.
    /// </summary>
    private async Task<ProfileInvoiceDryRunResult> CalculateDryRunAsync_Internal(
        int groupOwnerCode, string monthYear, CancellationToken ct)
    {
        // Re-use CalculateDryRunAsync with bypassDuplicateGuard: true
        var result = await CalculateDryRunAsync(groupOwnerCode, monthYear, bypassDuplicateGuard: true, ct);
        result.AlreadyExists    = false;
        result.WarningMessage   = null;
        return result;
    }

    /// <summary>
    /// Calls dbo.sp_GetNextNumber for the 'PCOM' stage and returns the new sequence number.
    /// The stored proc runs its own internal transaction with ROWLOCK on NumberControl,
    /// which is the same mechanism legacy PowerBuilder uses.
    /// </summary>
    private static async Task<long> GetNextPcomAsync(SqlConnection conn, SqlTransaction tx, CancellationToken ct)
    {
        using var cmd = new SqlCommand("dbo.sp_GetNextNumber", conn, tx)
        {
            CommandType = CommandType.StoredProcedure
        };
        cmd.Parameters.Add(new SqlParameter("@StageName", "PCOM"));
        var nextNoParam = new SqlParameter("@NextNo", SqlDbType.Decimal)
        {
            Precision  = 38,
            Scale      = 0,
            Direction  = ParameterDirection.Input,
            Value      = 1m
        };
        cmd.Parameters.Add(nextNoParam);

        using var reader = await cmd.ExecuteReaderAsync(ct);
        long nextNo = 0;
        if (await reader.ReadAsync(ct))
        {
            nextNo = reader.IsDBNull(0) ? 0L : Convert.ToInt64(reader.GetValue(0));
        }
        return nextNo;
    }

    /// <summary>
    /// Acquires a SQL Server application lock for the duration of <paramref name="tx"/>.
    /// Throws if the lock cannot be acquired within 10 seconds.
    /// </summary>
    private static async Task AcquireApplockAsync(
        SqlConnection conn, SqlTransaction tx, string lockName, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction  = tx;
        cmd.CommandText  = @"
            DECLARE @result INT;
            EXEC @result = sp_getapplock
                @Resource        = @lockName,
                @LockMode        = 'Exclusive',
                @LockOwner       = 'Transaction',
                @LockTimeout     = 10000;   -- 10 s
            IF @result < 0
                THROW 50001, 'Could not acquire profile-invoice applock. Concurrent save in progress.', 1;";
        cmd.Parameters.Add(new SqlParameter("@lockName", lockName));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<ProfileInvoiceRowDto>> GetSavedRowsAsync(int groupOwnerCode, string monthYear, CancellationToken ct = default)
    {
        var cleanMonth = (monthYear ?? string.Empty).Trim().Replace("-", "").ToUpperInvariant();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        // Lookups for friendly names
        var profileNames = new Dictionary<int, string>();
        var entityNames = new Dictionary<decimal, string>();
        var projectNames = new Dictionary<int, string>();
        var vendorNames = new Dictionary<int, string>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PrfOwn_code, profile_name FROM prof.Profile_Owners";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                profileNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT entity_code, Full_name FROM hrms.entity";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entityNames[reader.GetDecimal(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        var projectStacks = new Dictionary<int, string>();
        var projectBranches = new Dictionary<int, int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT p.project_Code, p.Proj_name, ISNULL(st.stack_name, ''), ISNULL(p.branch_code, 0)
                FROM mkt.Projects p
                LEFT JOIN setups.Stacks st ON st.stack_code = p.stack_cde";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int pCode = reader.GetInt32(0);
                projectNames[pCode] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
                projectStacks[pCode] = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                projectBranches[pCode] = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Vend_code, Vend_name FROM setups.vendors";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                vendorNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "—" : reader.GetString(1).Trim();
            }
        }

        var rows = new List<ProfileInvoiceRowDto>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT pi.cmp_prof_invoice_code, pi.entity_code, pi.invoice_to, pi.invoice_month,
                       pi.charge_percent, pi.total_income_pkr, pi.charged_amt_pkr, pi.charged_amt_usd,
                       pi.exchange_rate_code, pi.status, pi.remarks,
                       pi.Arrears, pi.shortcode, pi.share_amount, pi.ccy, pi.invoice_from,
                       pi.prfown_code, pi.prfgrp_own_code, pi.resource_type,
                       pi.project_code, pi.secondary_dev_code, pi.total_usd_cost,
                       pi.invoice_number, pi.exchange_rate, pi.charg_type_code,
                       pi.support_status, pi.interview_code, pi.interview_seq_code,
                       pi.month_days, pi.pro_rate_days,
                       ISNULL(pi.is_included, 1) AS is_included,
                       CASE WHEN ISNULL(p.profile_type,'')='E' OR ISNULL(po.Profile_type,'')='E' THEN 1 ELSE 0 END AS is_executive
                FROM dbo.Profile_invoicing pi
                LEFT JOIN mkt.Projects p ON p.project_code = pi.project_code
                LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = pi.prfown_code
                WHERE pi.prfgrp_own_code = @grp 
                  AND REPLACE(RTRIM(pi.invoice_month), '-', '') = @m
                ORDER BY pi.cmp_prof_invoice_code ASC";
            cmd.Parameters.Add(new SqlParameter("@grp", groupOwnerCode));
            cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                decimal? entCode = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
                int invTo = reader.IsDBNull(2) ? 1 : reader.GetInt32(2);
                int? pOwn = reader.IsDBNull(16) ? null : reader.GetInt32(16);
                int? pGrp = reader.IsDBNull(17) ? null : reader.GetInt32(17);
                int? prjCode = reader.IsDBNull(19) ? null : reader.GetInt32(19);
                int? secDev = reader.IsDBNull(20) ? null : reader.GetInt32(20);

                var row = new ProfileInvoiceRowDto
                {
                    CmpProfInvoiceCode = reader.IsDBNull(0) ? null : Convert.ToInt32(reader.GetValue(0)),
                    EntityCode = entCode,
                    EntityName = entCode.HasValue && entityNames.TryGetValue(entCode.Value, out var ename) ? ename : "—",
                    InvoiceTo = invTo,
                    InvoiceToName = vendorNames.TryGetValue(invTo, out var vname) ? vname : "—",
                    InvoiceMonth = reader.IsDBNull(3) ? cleanMonth : reader.GetString(3).Trim(),
                    ChargePercent = reader.IsDBNull(4) ? null : reader.GetDecimal(4),
                    TotalIncomePkr = reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    ChargedAmtPkr = reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                    ChargedAmtUsd = reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                    ExchangeRateCode = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    Status = reader.IsDBNull(9) ? null : reader.GetString(9).Trim(),
                    Remarks = reader.IsDBNull(10) ? null : reader.GetString(10).Trim(),
                    Arrears = reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                    Shortcode = reader.IsDBNull(12) ? null : reader.GetString(12).Trim(),
                    ShareAmount = reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                    Ccy = reader.IsDBNull(14) ? null : reader.GetInt32(14),
                    InvoiceFrom = reader.IsDBNull(15) ? null : reader.GetInt32(15),
                    PrfownCode = pOwn,
                    ProfileOwnerName = pOwn.HasValue && profileNames.TryGetValue(pOwn.Value, out var pname) ? pname : "—",
                    PrfgrpOwnCode = pGrp,
                    GroupOwnerName = pGrp.HasValue && profileNames.TryGetValue(pGrp.Value, out var gname) ? gname : "—",
                    ResourceType = reader.IsDBNull(18) ? null : reader.GetString(18).Trim(),
                    ProjectCode = prjCode,
                    ProjectName = prjCode.HasValue && projectNames.TryGetValue(prjCode.Value, out var projName) ? projName : "—",
                    Stack = prjCode.HasValue && projectStacks.TryGetValue(prjCode.Value, out var stkSaved) ? stkSaved : "",
                    BranchCode = prjCode.HasValue && projectBranches.TryGetValue(prjCode.Value, out var bSaved) ? bSaved : 0,
                    IsForeign = prjCode.HasValue && projectBranches.TryGetValue(prjCode.Value, out var bSavedF) && bSavedF == ForeignBranchCode,
                    SecondaryDevCode = secDev,
                    SecondaryDevName = secDev.HasValue && entityNames.TryGetValue(secDev.Value, out var sname) ? sname : "—",
                    TotalUsdCost = reader.IsDBNull(21) ? null : Convert.ToInt32(reader.GetValue(21)),
                    InvoiceNumber = reader.IsDBNull(22) ? null : reader.GetString(22).Trim(),
                    ExchangeRate = reader.IsDBNull(23) ? null : reader.GetDecimal(23),
                    ChargTypeCode = reader.IsDBNull(24) ? null : reader.GetInt32(24),
                    SupportStatus = reader.IsDBNull(25) ? null : reader.GetString(25).Trim(),
                    InterviewCode = reader.IsDBNull(26) ? null : reader.GetInt32(26),
                    InterviewSeqCode = reader.IsDBNull(27) ? null : reader.GetInt32(27),
                    MonthDays = reader.IsDBNull(28) ? null : reader.GetInt32(28),
                    ProRateDays = reader.IsDBNull(29) ? null : reader.GetInt32(29),
                    IsIncluded = Convert.ToBoolean(reader.GetValue(30)),
                    IsExecutive = Convert.ToInt32(reader.GetValue(31)) == 1,
                    Source = "Saved"
                };

                rows.Add(row);
            }
        }

        await PopulateServiceHeadNamesAsync(conn, rows, ct);
        return rows;
    }

    private static async Task PopulateServiceHeadNamesAsync(
        DbConnection conn,
        List<ProfileInvoiceRowDto> rows,
        CancellationToken ct)
    {
        var chargTypeCodes = rows
            .Where(r => r.ChargTypeCode.HasValue && r.ChargTypeCode.Value > 0)
            .Select(r => r.ChargTypeCode!.Value)
            .Distinct()
            .ToList();

        var chargibilityNames = new Dictionary<int, string>();
        if (chargTypeCodes.Count > 0)
        {
            using var chCmd = conn.CreateCommand();
            chCmd.CommandText = $"SELECT charg_type_code, resource_nature FROM setups.Chargibility WHERE charg_type_code IN ({string.Join(",", chargTypeCodes)})";
            using var chReader = await chCmd.ExecuteReaderAsync(ct);
            while (await chReader.ReadAsync(ct))
            {
                int cCode = chReader.GetInt32(0);
                string nature = chReader.IsDBNull(1) ? "" : chReader.GetString(1).Trim();
                if (!chargibilityNames.ContainsKey(cCode))
                    chargibilityNames[cCode] = nature;
            }
        }

        foreach (var row in rows)
        {
            string resType = row.ResourceType?.Trim().ToUpperInvariant() ?? "";
            string serviceHead = resType switch
            {
                "JH" => "Job Holder",
                "SP" => "Support Provider",
                "SL" => "Special",
                "DR" => "Second Resource",
                "BB" => "BD-Commission",
                "BE" => "BD Recurr. Comm. - EXE",
                "BR" => "BD Recurr. Comm. - REG",
                "I1" => "Interview Commission - 1st",
                "J1" => "Interview Commission - 2nd",
                "X1" => "DEV Recurr. Comm.",
                "TZ" => "TimeZone Allowance",
                "BO" => "Bonus",
                "TL" => "TL-Allounce",
                "BS" => "DEV/Marketing",
                "IT" => "Interview",
                "OE" => "",
                _   => ""
            };

            if (string.IsNullOrEmpty(serviceHead) && row.ChargTypeCode.HasValue
                && chargibilityNames.TryGetValue(row.ChargTypeCode.Value, out var cName))
            {
                serviceHead = cName;
            }

            // Fallback: show raw resource_type code if still empty
            row.ServiceHeadName = string.IsNullOrEmpty(serviceHead) ? resType : serviceHead;
        }
    }

    public async Task<bool> IsMonthFinalizedAsync(string monthYear, CancellationToken ct = default)
    {
        string cleanMonth = (monthYear ?? string.Empty).Trim().Replace("-", "").ToUpperInvariant();
        if (string.IsNullOrEmpty(cleanMonth)) return false;

        if (_finalizedMonthsCache.TryGetValue(cleanMonth, out var cached) && (DateTime.UtcNow - cached.CachedAt).TotalMinutes < 15)
        {
            return cached.IsFinalized;
        }

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.final_invoicing WHERE REPLACE(RTRIM(month_year), '-', '') = @m) THEN 1 ELSE 0 END";
        cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));
        var res = await cmd.ExecuteScalarAsync(ct);
        bool isFinalized = Convert.ToInt32(res ?? 0) == 1;
        _finalizedMonthsCache[cleanMonth] = (DateTime.UtcNow, isFinalized);
        return isFinalized;
    }

    public async Task<ProfileInvoiceRowUpdateResponse> UpdateRizvizShareIncludedAsync(
        int projectCode, ProfileInvoiceRowUpdateRequest request, string username, CancellationToken ct = default)
    {
        var response = new ProfileInvoiceRowUpdateResponse();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        string cleanMonth = (request.MonthYear ?? "").Trim().Replace("-", "").ToUpper();
        string scValue = (request.IsIncluded == true) ? "RS:1" : "RS:0";

        // 1. Fetch relevant JH or SL row to find grpOwnerCode and invoiceMonth
        int grpOwnerCode = request.GroupOwnerCode ?? 0;
        string invoiceMonth = cleanMonth;
        string currSc = "";

        using (var cmdFind = conn.CreateCommand())
        {
            cmdFind.CommandText = @"
                SELECT TOP 1 prfgrp_own_code, invoice_month, ISNULL(shortcode, '')
                FROM dbo.Profile_invoicing
                WHERE project_code = @p
                  AND (@m = '' OR REPLACE(RTRIM(invoice_month), '-', '') = @m)
                  AND resource_type IN ('JH', 'SL')
                ORDER BY CASE WHEN resource_type = 'JH' THEN 1 ELSE 2 END";
            cmdFind.Parameters.Add(Param("@p", projectCode));
            cmdFind.Parameters.Add(Param("@m", cleanMonth));
            using var rdr = await cmdFind.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                if (grpOwnerCode == 0) grpOwnerCode = rdr.GetInt32(0);
                if (string.IsNullOrEmpty(invoiceMonth)) invoiceMonth = rdr.GetString(1).Trim().Replace("-", "").ToUpper();
                currSc = rdr.GetString(2);
            }
        }

        if (string.IsNullOrEmpty(invoiceMonth))
        {
            response.Success = false;
            response.Message = $"Project #{projectCode} not found in profile invoicing.";
            return response;
        }

        bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

        using (var tx = await conn.BeginTransactionAsync(ct))
        {
            try
            {
                using var cmdUpd = conn.CreateCommand();
                cmdUpd.Transaction = (DbTransaction)tx;
                cmdUpd.CommandText = @"
                    UPDATE dbo.Profile_invoicing
                    SET shortcode = @sc,
                        last_modified_by = @user,
                        last_modified_time = GETDATE()
                    WHERE project_code = @p
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                      AND resource_type IN ('JH', 'SL')";
                cmdUpd.Parameters.Add(Param("@sc", scValue));
                cmdUpd.Parameters.Add(Param("@user", string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username)));
                cmdUpd.Parameters.Add(Param("@p", projectCode));
                cmdUpd.Parameters.Add(Param("@m", invoiceMonth));
                await cmdUpd.ExecuteNonQueryAsync(ct);

                // Audit log if finalized
                if (isFinalized && currSc != scValue)
                {
                    using var cmdLog = conn.CreateCommand();
                    cmdLog.Transaction = (DbTransaction)tx;
                    cmdLog.CommandText = @"
                        INSERT INTO dbo.Profile_invoice_audit_log
                        (username, timestamp, invoice_month, project_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES (@u, GETDATE(), @m, @p, 'rizviz_share_included', @old, @new, 1)";
                    cmdLog.Parameters.Add(Param("@u", username));
                    cmdLog.Parameters.Add(Param("@m", invoiceMonth));
                    cmdLog.Parameters.Add(Param("@p", projectCode));
                    cmdLog.Parameters.Add(Param("@old", currSc.StartsWith("RS:1") ? "1" : "0"));
                    cmdLog.Parameters.Add(Param("@new", scValue.StartsWith("RS:1") ? "1" : "0"));
                    await cmdLog.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }

        var excelView = await GetExcelViewAsync(grpOwnerCode, invoiceMonth, ct);
        response.ExcelView = excelView;
        response.Success = true;
        response.Message = $"Rizviz Share for Project #{projectCode} updated.";
        return response;
    }

    public async Task<ProfileInvoiceRowUpdateResponse> UpdateRowAsync(
        long cmpProfInvoiceCode, ProfileInvoiceRowUpdateRequest request, string username, CancellationToken ct = default)
    {
        if (cmpProfInvoiceCode < 0)
        {
            int projectCode = (int)(-cmpProfInvoiceCode);
            return await UpdateRizvizShareIncludedAsync(projectCode, request, username, ct);
        }

        var response = new ProfileInvoiceRowUpdateResponse();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        // 1. Fetch current row state
        string invoiceMonth = "";
        int grpOwnerCode = 0;
        decimal currIncome = 0m;
        decimal currChgPkr = 0m;
        decimal currChgUsd = 0m;
        decimal currRate = 0m;
        decimal currPct = 0m;
        int currCcy = 1;
        bool currIsIncludedBool = true;
        decimal currArrears = 0m;
        decimal currShare = 0m;
        decimal currCost = 0m;
        int? currProjCode = null;
        int currProDays = 0;
        int currMonthDays = 0;
        string currRemarks = "";
        string currStatus = "P";
        string currInvNum = "";
        bool exists = false;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT invoice_month, prfgrp_own_code, ISNULL(total_income_pkr, 0),
                       ISNULL(charged_amt_pkr, 0), ISNULL(charged_amt_usd, 0),
                       ISNULL(exchange_rate, 0), ISNULL(charge_percent, 0), ISNULL(ccy, 1),
                       ISNULL(is_included, 1), ISNULL(arrears, 0), ISNULL(share_amount, 0),
                       ISNULL(total_usd_cost, 0), project_code, ISNULL(pro_rate_days, 0), ISNULL(month_days, 0),
                       ISNULL(remarks, ''), ISNULL(status, 'P'), ISNULL(invoice_number, '')
                FROM dbo.Profile_invoicing
                WHERE cmp_prof_invoice_code = @code";
            cmd.Parameters.Add(Param("@code", cmpProfInvoiceCode));
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                exists = true;
                invoiceMonth = reader.GetString(0).Trim();
                grpOwnerCode = reader.GetInt32(1);
                currIncome   = reader.GetDecimal(2);
                currChgPkr   = reader.GetDecimal(3);
                currChgUsd   = reader.GetDecimal(4);
                currRate     = reader.GetDecimal(5);
                currPct      = reader.GetDecimal(6);
                currCcy      = reader.GetInt32(7);
                currIsIncludedBool = reader.GetBoolean(8);
                currArrears  = reader.GetDecimal(9);
                currShare    = reader.GetDecimal(10);
                currCost     = reader.IsDBNull(11) ? 0m : Convert.ToDecimal(reader.GetValue(11));
                currProjCode = reader.IsDBNull(12) ? null : reader.GetInt32(12);
                currProDays  = reader.GetInt32(13);
                currMonthDays= reader.GetInt32(14);
                currRemarks  = reader.GetString(15);
                currStatus   = reader.GetString(16);
                currInvNum   = reader.GetString(17);
            }
        }

        if (!exists)
        {
            response.Success = false;
            response.Message = $"Invoice row #{cmpProfInvoiceCode} not found.";
            return response;
        }

        decimal? currProjRate = null;
        string currProjSalaryRate = "";
        if (currProjCode.HasValue && currProjCode.Value > 0)
        {
            using var cmdP = conn.CreateCommand();
            cmdP.CommandText = "SELECT ISNULL(proj_rate, 0), ISNULL(salary_rate, '') FROM mkt.Projects WHERE project_code = @p";
            cmdP.Parameters.Add(Param("@p", currProjCode.Value));
            using var rdrP = await cmdP.ExecuteReaderAsync(ct);
            if (await rdrP.ReadAsync(ct))
            {
                currProjRate = rdrP.GetDecimal(0);
                currProjSalaryRate = rdrP.GetString(1);
            }
        }

        bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

        // 3. Validation
        if (request.TotalIncomePkr.HasValue && request.TotalIncomePkr.Value < 0)
        {
            response.Success = false;
            response.Message = "Total income PKR cannot be negative.";
            return response;
        }
        if (request.ChargePercent.HasValue && (request.ChargePercent.Value < 0 || request.ChargePercent.Value > 100))
        {
            response.Success = false;
            response.Message = "Charge percent must be between 0 and 100.";
            return response;
        }
        if (request.ExchangeRate.HasValue && request.ExchangeRate.Value < 0)
        {
            response.Success = false;
            response.Message = "Exchange rate cannot be negative.";
            return response;
        }
        if (request.Arrears.HasValue && request.Arrears.Value < 0)
        {
            response.Success = false;
            response.Message = "Arrears cannot be negative.";
            return response;
        }
        if (request.ShareAmount.HasValue && request.ShareAmount.Value < 0)
        {
            response.Success = false;
            response.Message = "Share amount cannot be negative.";
            return response;
        }
        if (request.AgreedRate.HasValue && request.AgreedRate.Value < 0)
        {
            response.Success = false;
            response.Message = "Project rate cannot be negative.";
            return response;
        }

        // 4. Recalculate amounts if relevant fields changed
        decimal newIncome = request.TotalIncomePkr ?? currIncome;
        decimal newPct    = request.ChargePercent ?? currPct;
        decimal newRate   = request.ExchangeRate ?? currRate;

        decimal newChgPkr = currChgPkr;
        decimal newChgUsd = currChgUsd;

        if (request.ChargedAmtUsd.HasValue)
        {
            decimal val = Math.Round(request.ChargedAmtUsd.Value, 0, MidpointRounding.AwayFromZero);
            decimal share = request.ShareAmount ?? currShare;
            newChgUsd = val + share;
            if (newRate > 0)
            {
                newChgPkr = Math.Round(newChgUsd * newRate, 2, MidpointRounding.AwayFromZero);
            }
        }
        else if (request.TotalIncomePkr.HasValue || request.ChargePercent.HasValue || request.ExchangeRate.HasValue)
        {
            if (newPct > 0)
            {
                newChgPkr = Math.Round((newIncome * newPct) / 100m, 2, MidpointRounding.AwayFromZero);
            }
            else
            {
                newChgPkr = newIncome;
            }

            if (currCcy == 2)
            {
                newChgUsd = newIncome;
            }
            else if (newRate > 0)
            {
                newChgUsd = Math.Round(newChgPkr / newRate, 0, MidpointRounding.AwayFromZero);
            }
        }

        // 5. Update row in DB within a transaction
        // NOTE: Total Cost / Total USD (total_usd_cost) is strictly immutable during all Excel Sheet View operations.
        // It must NEVER be recalculated or overwritten.
        using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = (DbTransaction)tx;
                cmd.CommandText = @"
                    UPDATE dbo.Profile_invoicing
                    SET invoice_number = COALESCE(@invNum, invoice_number),
                        remarks = COALESCE(@remarks, remarks),
                        status = COALESCE(@status, status),
                        total_income_pkr = COALESCE(@income, total_income_pkr),
                        charge_percent = COALESCE(@pct, charge_percent),
                        exchange_rate = COALESCE(@rate, exchange_rate),
                        arrears = COALESCE(@arrears, arrears),
                        share_amount = COALESCE(@share, share_amount),
                        pro_rate_days = COALESCE(@proDays, pro_rate_days),
                        month_days = COALESCE(@monthDays, month_days),
                        charged_amt_pkr = @chgPkr,
                        charged_amt_usd = @chgUsd,
                        is_included = COALESCE(@isInc, is_included),
                        applied_charges = COALESCE(@appliedCharges, applied_charges),
                        actual_charges = COALESCE(@actualCharges, actual_charges),
                        last_modified_by = @user,
                        last_modified_time = GETDATE()
                    WHERE cmp_prof_invoice_code = @code";

                cmd.Parameters.Add(ParamOrNull("@invNum", request.InvoiceNumber, 10));
                cmd.Parameters.Add(ParamOrNull("@remarks", request.Remarks, 300));
                cmd.Parameters.Add(ParamOrNull("@status", request.Status, 1));
                cmd.Parameters.Add(ParamOrNull("@income", request.TotalIncomePkr));
                cmd.Parameters.Add(ParamOrNull("@pct", request.ChargePercent));
                cmd.Parameters.Add(ParamOrNull("@rate", request.ExchangeRate));
                cmd.Parameters.Add(ParamOrNull("@arrears", request.Arrears));
                cmd.Parameters.Add(ParamOrNull("@share", request.ShareAmount));
                cmd.Parameters.Add(ParamOrNull("@proDays", request.ProRateDays));
                cmd.Parameters.Add(ParamOrNull("@monthDays", request.MonthDays));
                cmd.Parameters.Add(Param("@chgPkr", newChgPkr));
                cmd.Parameters.Add(Param("@chgUsd", newChgUsd));
                cmd.Parameters.Add(ParamOrNull("@isInc", request.IsIncluded));
                cmd.Parameters.Add(ParamOrNull("@appliedCharges", request.AppliedCharges.HasValue ? (int)Math.Round(request.AppliedCharges.Value) : (int?)null));
                cmd.Parameters.Add(ParamOrNull("@actualCharges", request.ActualCharges.HasValue ? (int)Math.Round(request.ActualCharges.Value) : (int?)null));
                cmd.Parameters.Add(Param("@user", string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username)));
                cmd.Parameters.Add(Param("@code", cmpProfInvoiceCode));

                await cmd.ExecuteNonQueryAsync(ct);
            }

            // Project rate update if applicable
            if (request.AgreedRate.HasValue && currProjCode.HasValue && currProjCode.Value > 0)
            {
                using var cmdProj = conn.CreateCommand();
                cmdProj.Transaction = (DbTransaction)tx;
                cmdProj.CommandText = "UPDATE mkt.Projects SET proj_rate = @pr WHERE project_code = @p";
                cmdProj.Parameters.Add(Param("@pr", request.AgreedRate.Value));
                cmdProj.Parameters.Add(Param("@p", currProjCode.Value));
                await cmdProj.ExecuteNonQueryAsync(ct);
            }
            if (request.SalaryRate != null && currProjCode.HasValue && currProjCode.Value > 0)
            {
                using var cmdProj = conn.CreateCommand();
                cmdProj.Transaction = (DbTransaction)tx;
                cmdProj.CommandText = "UPDATE mkt.Projects SET salary_rate = @sr WHERE project_code = @p";
                cmdProj.Parameters.Add(ParamOrNull("@sr", request.SalaryRate, 50));
                cmdProj.Parameters.Add(Param("@p", currProjCode.Value));
                await cmdProj.ExecuteNonQueryAsync(ct);
            }
            if ((request.ProRateDays.HasValue || request.MonthDays.HasValue) && currProjCode.HasValue && currProjCode.Value > 0)
            {
                using var cmdPIn = conn.CreateCommand();
                cmdPIn.Transaction = (DbTransaction)tx;
                cmdPIn.CommandText = @"UPDATE mkt.project_invoicing 
                                      SET pro_rate_days = COALESCE(@pro, pro_rate_days),
                                          month_days = COALESCE(@mon, month_days)
                                      WHERE project_code = @p AND REPLACE(RTRIM(month_year), '-', '') = @m";
                cmdPIn.Parameters.Add(ParamOrNull("@pro", request.ProRateDays));
                cmdPIn.Parameters.Add(ParamOrNull("@mon", request.MonthDays));
                cmdPIn.Parameters.Add(Param("@p", currProjCode.Value));
                cmdPIn.Parameters.Add(Param("@m", invoiceMonth.Replace("-", "").ToUpperInvariant()));
                await cmdPIn.ExecuteNonQueryAsync(ct);
            }

            // 5b. Save audit log for each modified field into dbo.profile_invoice_audit_log
            var auditLogs = new List<(string Field, string? OldVal, string? NewVal)>();

            if (request.IsIncluded.HasValue && request.IsIncluded.Value != currIsIncludedBool)
            {
                auditLogs.Add(("is_included", currIsIncludedBool ? "1" : "0", request.IsIncluded.Value ? "1" : "0"));
            }
            if (request.ChargedAmtUsd.HasValue && newChgUsd != currChgUsd)
            {
                auditLogs.Add(("charged_amt_usd", currChgUsd.ToString("0.##"), newChgUsd.ToString("0.##")));
            }
            if (request.TotalIncomePkr.HasValue && newIncome != currIncome)
            {
                auditLogs.Add(("total_income_pkr", currIncome.ToString("0.##"), newIncome.ToString("0.##")));
            }
            if (request.ExchangeRate.HasValue && newRate != currRate)
            {
                auditLogs.Add(("exchange_rate", currRate.ToString("0.##"), newRate.ToString("0.##")));
            }
            if (request.ChargePercent.HasValue && newPct != currPct)
            {
                auditLogs.Add(("charge_percent", currPct.ToString("0.##"), newPct.ToString("0.##")));
            }
            if (request.Arrears.HasValue && request.Arrears.Value != currArrears)
            {
                auditLogs.Add(("arrears", currArrears.ToString("0.##"), request.Arrears.Value.ToString("0.##")));
            }
            if (request.ShareAmount.HasValue && request.ShareAmount.Value != currShare)
            {
                auditLogs.Add(("share_amount", currShare.ToString("0.##"), request.ShareAmount.Value.ToString("0.##")));
            }
            if (request.Remarks != null && request.Remarks.Trim() != currRemarks.Trim())
            {
                auditLogs.Add(("remarks", currRemarks.Trim(), request.Remarks.Trim()));
            }
            if (request.AgreedRate.HasValue && currProjRate.HasValue && request.AgreedRate.Value != currProjRate.Value)
            {
                auditLogs.Add(("agreed_rate", currProjRate.Value.ToString("0.##"), request.AgreedRate.Value.ToString("0.##")));
            }
            if (request.SalaryRate != null && request.SalaryRate.Trim() != currProjSalaryRate.Trim())
            {
                auditLogs.Add(("salary_rate", currProjSalaryRate.Trim(), request.SalaryRate.Trim()));
            }
            if (request.ProRateDays.HasValue && request.ProRateDays.Value != currProDays)
            {
                auditLogs.Add(("pro_rate_days", currProDays.ToString(), request.ProRateDays.Value.ToString()));
            }
            if (request.MonthDays.HasValue && request.MonthDays.Value != currMonthDays)
            {
                auditLogs.Add(("month_days", currMonthDays.ToString(), request.MonthDays.Value.ToString()));
            }
            if (request.Status != null && request.Status.Trim() != currStatus.Trim())
            {
                auditLogs.Add(("status", currStatus.Trim(), request.Status.Trim()));
            }
            if (request.InvoiceNumber != null && request.InvoiceNumber.Trim() != currInvNum.Trim())
            {
                auditLogs.Add(("invoice_number", currInvNum.Trim(), request.InvoiceNumber.Trim()));
            }

            if (auditLogs.Count > 0)
            {
                string userLog = string.IsNullOrWhiteSpace(username) ? "System" : username.Trim();
                foreach (var log in auditLogs)
                {
                    using var cmdAudit = conn.CreateCommand();
                    cmdAudit.Transaction = (DbTransaction)tx;
                    cmdAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @code, @field, @old, @new, @isFinalized)";
                    cmdAudit.Parameters.Add(Param("@user", userLog));
                    cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
                    cmdAudit.Parameters.Add(Param("@code", cmpProfInvoiceCode));
                    cmdAudit.Parameters.Add(Param("@field", log.Field));
                    cmdAudit.Parameters.Add(ParamOrNull("@old", log.OldVal));
                    cmdAudit.Parameters.Add(ParamOrNull("@new", log.NewVal));
                    cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdAudit.ExecuteNonQueryAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            response.Success = false;
            response.Message = $"Database update failed: {ex.Message}";
            return response;
        }

        // 6. Recalculate group totals for this month (only included rows!)
        decimal totalUsd = 0m;
        decimal totalPkr = 0m;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT ISNULL(SUM(charged_amt_usd), 0),
                       ISNULL(SUM(total_income_pkr), 0)
                FROM dbo.Profile_invoicing
                WHERE prfgrp_own_code = @grp 
                  AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                  AND (is_included = 1 OR is_included IS NULL)";
            cmd.Parameters.Add(Param("@grp", grpOwnerCode));
            cmd.Parameters.Add(Param("@m", invoiceMonth.Replace("-", "").ToUpperInvariant()));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                totalUsd = reader.GetDecimal(0);
                totalPkr = reader.GetDecimal(1);
            }
        }

        // 7. Get the updated row
        var updatedRows = await GetSavedRowsAsync(grpOwnerCode, invoiceMonth, ct);
        var updatedRow = updatedRows.FirstOrDefault(r => r.CmpProfInvoiceCode == cmpProfInvoiceCode);

        // 8. Get updated Excel View so all UI totals and row amounts update live in response
        var excelView = await GetExcelViewAsync(grpOwnerCode, invoiceMonth, ct);

        response.Success = true;
        response.UpdatedRow = updatedRow;
        response.TotalUsdSum = totalUsd;
        response.TotalPkrSum = totalPkr;
        response.ExcelView = excelView;
        return response;
    }

    public async Task<ProfileInvoiceRowUpdateResponse> UpdateProjectRowAsync(
        int projectCode, string monthYear, int groupOwnerCode,
        ProfileInvoiceProjectUpdateRequest request, string username, CancellationToken ct = default)
    {
        var response = new ProfileInvoiceRowUpdateResponse();
        if (projectCode <= 0)
        {
            response.Success = false;
            response.Message = "Valid projectCode is required.";
            return response;
        }

        if (request == null)
        {
            response.Success = false;
            response.Message = "Request body is required.";
            return response;
        }

        if (request.AgreedRate.HasValue && request.AgreedRate.Value < 0)
        {
            response.Success = false;
            response.Message = "Project rate cannot be negative.";
            return response;
        }

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        string cleanMonth = (monthYear ?? "").Trim().Replace("-", "").ToUpperInvariant();
        bool isFinalized = await IsMonthFinalizedAsync(cleanMonth, ct);

        // Fetch current project values & verify project exists
        decimal currRate = 0m;
        string currSalaryRate = "";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT ISNULL(proj_rate, 0), ISNULL(salary_rate, '') FROM mkt.Projects WHERE project_code = @p";
            cmd.Parameters.Add(Param("@p", projectCode));
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                currRate = reader.GetDecimal(0);
                currSalaryRate = reader.GetString(1);
            }
            else
            {
                response.Success = false;
                response.Message = $"Project #{projectCode} not found in database.";
                return response;
            }
        }

        int currProDays = 0;
        int currMonthDays = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT ISNULL(pro_rate_days, 0), ISNULL(month_days, 0) 
                              FROM mkt.project_invoicing 
                              WHERE project_code = @p AND REPLACE(RTRIM(month_year), '-', '') = @m AND resource_type IN ('JH', 'SL')";
            cmd.Parameters.Add(Param("@p", projectCode));
            cmd.Parameters.Add(Param("@m", cleanMonth));
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                currProDays = reader.GetInt32(0);
                currMonthDays = reader.GetInt32(1);
            }
        }

        using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Update mkt.Projects if rate changed (matches PowerBuilder: UPDATE mkt.Projects SET proj_rate = :data WHERE project_code = :project_code)
            // Agreed Rate has ZERO effect on applied or actual charges in dbo.Profile_invoicing
            if (request.AgreedRate.HasValue)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = (DbTransaction)tx;
                cmd.CommandText = @"
                    UPDATE mkt.Projects 
                    SET proj_rate = @rate
                    WHERE project_code = @p";
                cmd.Parameters.Add(Param("@rate", request.AgreedRate.Value));
                cmd.Parameters.Add(Param("@p", projectCode));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            int effectiveGrp = groupOwnerCode > 0 ? groupOwnerCode : (request.GroupOwnerCode > 0 ? request.GroupOwnerCode : 0);

            // Update Applied Charges in applied_charges on dbo.Profile_invoicing
            // Rule: Target the primary row (preferring Job Holder 'JH', fallback to 'SL' or lowest code)
            // When applied charges change, actual charges on target row also gets updated accordingly.
            if (request.AppliedCharges.HasValue)
            {
                using var cmdApplied = conn.CreateCommand();
                cmdApplied.Transaction = (DbTransaction)tx;
                cmdApplied.CommandText = @"
                    DECLARE @targetCode int = NULL;

                    SELECT TOP 1 @targetCode = cmp_prof_invoice_code 
                    FROM dbo.Profile_invoicing 
                    WHERE project_code = @p 
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                      AND (@grp = 0 OR prfgrp_own_code = @grp OR prfown_code = @grp)
                    ORDER BY CASE WHEN resource_type = 'JH' THEN 1 WHEN resource_type = 'SL' THEN 2 ELSE 3 END, cmp_prof_invoice_code ASC;

                    IF @targetCode IS NOT NULL
                    BEGIN
                        UPDATE dbo.Profile_invoicing 
                        SET applied_charges = @applied,
                            actual_charges = @actual,
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @targetCode;

                        -- Clean up only the other child rows of this project so they don't keep duplicate applied/actual
                        UPDATE dbo.Profile_invoicing
                        SET applied_charges = NULL,
                            actual_charges = NULL
                        WHERE project_code = @p 
                          AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                          AND (@grp = 0 OR prfgrp_own_code = @grp OR prfown_code = @grp)
                          AND cmp_prof_invoice_code <> @targetCode;
                    END";

                int appVal = (int)Math.Round(request.AppliedCharges.Value, 0, MidpointRounding.AwayFromZero);
                int actVal = request.ActualCharges.HasValue ? (int)Math.Round(request.ActualCharges.Value, 0, MidpointRounding.AwayFromZero) : appVal;
                cmdApplied.Parameters.Add(Param("@applied", appVal));
                cmdApplied.Parameters.Add(Param("@actual", actVal));
                cmdApplied.Parameters.Add(Param("@user", string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username)));
                cmdApplied.Parameters.Add(Param("@p", projectCode));
                cmdApplied.Parameters.Add(Param("@m", cleanMonth));
                cmdApplied.Parameters.Add(Param("@grp", effectiveGrp));
                await cmdApplied.ExecuteNonQueryAsync(ct);
            }
            else if (request.ActualCharges.HasValue)
            {
                using var cmdActual = conn.CreateCommand();
                cmdActual.Transaction = (DbTransaction)tx;
                cmdActual.CommandText = @"
                    DECLARE @targetCode int = NULL;

                    SELECT TOP 1 @targetCode = cmp_prof_invoice_code 
                    FROM dbo.Profile_invoicing 
                    WHERE project_code = @p 
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                      AND (@grp = 0 OR prfgrp_own_code = @grp OR prfown_code = @grp)
                    ORDER BY CASE WHEN resource_type = 'JH' THEN 1 WHEN resource_type = 'SL' THEN 2 ELSE 3 END, cmp_prof_invoice_code ASC;

                    IF @targetCode IS NOT NULL
                    BEGIN
                        UPDATE dbo.Profile_invoicing 
                        SET actual_charges = @actual,
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @targetCode;

                        -- Clean up only other child rows so they don't keep duplicate actual
                        UPDATE dbo.Profile_invoicing
                        SET actual_charges = NULL
                        WHERE project_code = @p 
                          AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                          AND (@grp = 0 OR prfgrp_own_code = @grp OR prfown_code = @grp)
                          AND cmp_prof_invoice_code <> @targetCode;
                    END";

                cmdActual.Parameters.Add(Param("@actual", (int)Math.Round(request.ActualCharges.Value, 0, MidpointRounding.AwayFromZero)));
                cmdActual.Parameters.Add(Param("@user", string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username)));
                cmdActual.Parameters.Add(Param("@p", projectCode));
                cmdActual.Parameters.Add(Param("@m", cleanMonth));
                cmdActual.Parameters.Add(Param("@grp", effectiveGrp));
                await cmdActual.ExecuteNonQueryAsync(ct);
            }

            // Update salary rate if changed
            if (request.SalaryRate != null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = (DbTransaction)tx;
                cmd.CommandText = @"
                    UPDATE mkt.Projects 
                    SET salary_rate = @sal
                    WHERE project_code = @p";
                cmd.Parameters.Add(ParamOrNull("@sal", request.SalaryRate, 50));
                cmd.Parameters.Add(Param("@p", projectCode));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // Update days if changed
            if (request.ProRateDays.HasValue || request.MonthDays.HasValue)
            {
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = (DbTransaction)tx;
                    cmd.CommandText = @"
                        UPDATE mkt.project_invoicing 
                        SET pro_rate_days = COALESCE(@pro, pro_rate_days),
                            month_days = COALESCE(@mon, month_days)
                        WHERE project_code = @p AND REPLACE(RTRIM(month_year), '-', '') = @m";
                    cmd.Parameters.Add(ParamOrNull("@pro", request.ProRateDays));
                    cmd.Parameters.Add(ParamOrNull("@mon", request.MonthDays));
                    cmd.Parameters.Add(Param("@p", projectCode));
                    cmd.Parameters.Add(Param("@m", cleanMonth));
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = (DbTransaction)tx;
                    cmd.CommandText = @"
                        UPDATE dbo.Profile_invoicing 
                        SET pro_rate_days = COALESCE(@pro, pro_rate_days),
                            month_days = COALESCE(@mon, month_days)
                        WHERE project_code = @p AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                    cmd.Parameters.Add(ParamOrNull("@pro", request.ProRateDays));
                    cmd.Parameters.Add(ParamOrNull("@mon", request.MonthDays));
                    cmd.Parameters.Add(Param("@p", projectCode));
                    cmd.Parameters.Add(Param("@m", cleanMonth));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }

            // Audit log tracking
            var auditLogs = new List<(string Field, string? OldVal, string? NewVal)>();

            // Update Project Name if changed
            if (request.ProjectName != null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = (DbTransaction)tx;
                cmd.CommandText = @"UPDATE mkt.Projects SET Proj_name = @pname WHERE project_code = @p";
                cmd.Parameters.Add(ParamOrNull("@pname", request.ProjectName, 200));
                cmd.Parameters.Add(Param("@p", projectCode));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // Update Job Type if changed
            if (request.JobType != null)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = (DbTransaction)tx;
                cmd.CommandText = @"UPDATE mkt.Projects SET job_type = @jtype WHERE project_code = @p";
                cmd.Parameters.Add(ParamOrNull("@jtype", request.JobType, 50));
                cmd.Parameters.Add(Param("@p", projectCode));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // KAAM 1 Rule 2: Project Header Inc toggle (is_included)
            if (request.IsIncluded.HasValue)
            {
                bool currInc = true;
                using (var cmdCurr = conn.CreateCommand())
                {
                    cmdCurr.Transaction = (DbTransaction)tx;
                    cmdCurr.CommandText = @"
                        SELECT TOP 1 ISNULL(is_included, 1) 
                        FROM dbo.Profile_invoicing
                        WHERE project_code = @p 
                          AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                        ORDER BY CASE WHEN resource_type = 'JH' THEN 1 WHEN resource_type = 'DR' THEN 2 ELSE 3 END";
                    cmdCurr.Parameters.Add(Param("@p", projectCode));
                    cmdCurr.Parameters.Add(Param("@m", cleanMonth));
                    var currIncObj = await cmdCurr.ExecuteScalarAsync(ct);
                    if (currIncObj != null && currIncObj != DBNull.Value)
                    {
                        currInc = Convert.ToBoolean(currIncObj);
                    }
                }

                if (currInc != request.IsIncluded.Value)
                {
                    using var cmdInc = conn.CreateCommand();
                    cmdInc.Transaction = (DbTransaction)tx;
                    cmdInc.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET is_included = @inc
                        WHERE project_code = @p
                          AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                          AND (resource_type IN ('JH', 'DR') OR resource_type IS NULL)";
                    cmdInc.Parameters.Add(Param("@inc", request.IsIncluded.Value ? 1 : 0));
                    cmdInc.Parameters.Add(Param("@p", projectCode));
                    cmdInc.Parameters.Add(Param("@m", cleanMonth));
                    int affected = await cmdInc.ExecuteNonQueryAsync(ct);
                    if (affected == 0)
                    {
                        using var cmdFallback = conn.CreateCommand();
                        cmdFallback.Transaction = (DbTransaction)tx;
                        cmdFallback.CommandText = @"
                            UPDATE dbo.Profile_invoicing
                            SET is_included = @inc
                            WHERE project_code = @p
                              AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                        cmdFallback.Parameters.Add(Param("@inc", request.IsIncluded.Value ? 1 : 0));
                        cmdFallback.Parameters.Add(Param("@p", projectCode));
                        cmdFallback.Parameters.Add(Param("@m", cleanMonth));
                        await cmdFallback.ExecuteNonQueryAsync(ct);
                    }

                    auditLogs.Add(("is_included", currInc ? "1" : "0", request.IsIncluded.Value ? "1" : "0"));
                }
            }
            if (request.AgreedRate.HasValue && request.AgreedRate.Value != currRate)
            {
                auditLogs.Add(("agreed_rate", currRate.ToString("0.##"), request.AgreedRate.Value.ToString("0.##")));
            }
            if (request.ActualCharges.HasValue)
            {
                auditLogs.Add(("actual_charges", "", request.ActualCharges.Value.ToString("0.##")));
            }
            if (request.SalaryRate != null && request.SalaryRate != currSalaryRate)
            {
                auditLogs.Add(("salary_rate", currSalaryRate, request.SalaryRate));
            }
            if (request.ProRateDays.HasValue && request.ProRateDays.Value != currProDays)
            {
                auditLogs.Add(("pro_rate_days", currProDays.ToString(), request.ProRateDays.Value.ToString()));
            }
            if (request.MonthDays.HasValue && request.MonthDays.Value != currMonthDays)
            {
                auditLogs.Add(("month_days", currMonthDays.ToString(), request.MonthDays.Value.ToString()));
            }

            if (auditLogs.Count > 0)
            {
                string userLog = string.IsNullOrWhiteSpace(username) ? "System" : username.Trim();
                foreach (var log in auditLogs)
                {
                    using var cmdAudit = conn.CreateCommand();
                    cmdAudit.Transaction = (DbTransaction)tx;
                    cmdAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, project_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @p, @field, @old, @new, @isFinalized)";
                    cmdAudit.Parameters.Add(Param("@user", userLog));
                    cmdAudit.Parameters.Add(Param("@m", cleanMonth));
                    cmdAudit.Parameters.Add(Param("@p", projectCode));
                    cmdAudit.Parameters.Add(Param("@field", log.Field));
                    cmdAudit.Parameters.Add(ParamOrNull("@old", log.OldVal));
                    cmdAudit.Parameters.Add(ParamOrNull("@new", log.NewVal));
                    cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdAudit.ExecuteNonQueryAsync(ct);
                }
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            response.Success = false;
            response.Message = $"Database update failed: {ex.Message}";
            return response;
        }

        // Return updated ExcelView (reads committed database values)
        var excelView = await GetExcelViewAsync(groupOwnerCode, cleanMonth, ct);
        response.Success = true;
        response.Message = request.AgreedRate.HasValue
            ? $"Project #{projectCode} Agreed Rate successfully updated to ${request.AgreedRate.Value:N0}."
            : $"Project #{projectCode} details successfully updated.";
        response.ExcelView = excelView;
        return response;
    }

    // PB line 13497: only branch_code = 5 shows branch_name, other branches remain blank
    public const int ForeignBranchCode = 5;

    public Task<ProfileInvoiceExcelViewResult> GetExcelViewAsync(
        int groupOwnerCode, string monthYear, CancellationToken ct = default)
        => GetExcelViewAsync(groupOwnerCode, monthYear, false, null, ct);

    public async Task<ProfileInvoiceExcelViewResult> GetExcelViewAsync(
        int groupOwnerCode, string monthYear, bool processedOnly, int? specificOwnerCode = null, CancellationToken ct = default, bool excludeToBeDiscussed = false)
    {
        string cleanMonth = (monthYear ?? string.Empty).Trim().Replace("-", "").ToUpperInvariant();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await EnsureProfileLookupsCachedAsync(conn, ct);

        // 1. Resolve Group Owner / Recipient Owner Code and Name
        int effectiveGroupCode = (specificOwnerCode.HasValue && specificOwnerCode.Value > 0)
            ? specificOwnerCode.Value
            : groupOwnerCode;
        string groupOwnerName = "";

        if (_cachedOwners != null && _cachedOwners.TryGetValue(groupOwnerCode, out var ownerInfo))
        {
            if (processedOnly || (specificOwnerCode.HasValue && specificOwnerCode.Value > 0))
            {
                groupOwnerName = _cachedOwners.TryGetValue(effectiveGroupCode, out var effOwner) && !string.IsNullOrWhiteSpace(effOwner.Name)
                    ? effOwner.Name
                    : $"Owner #{effectiveGroupCode}";
            }
            else
            {
                if (ownerInfo.ParentCode > 0 && ownerInfo.ParentCode != groupOwnerCode)
                {
                    effectiveGroupCode = ownerInfo.ResolvedGrp > 0 ? ownerInfo.ResolvedGrp : ownerInfo.ParentCode;
                    groupOwnerName = string.IsNullOrWhiteSpace(ownerInfo.ResolvedGrpName) ? ownerInfo.Name : ownerInfo.ResolvedGrpName;
                }
                else
                {
                    effectiveGroupCode = groupOwnerCode;
                    groupOwnerName = ownerInfo.Name;
                }
            }
        }
        else if (processedOnly || (specificOwnerCode.HasValue && specificOwnerCode.Value > 0))
        {
            // For processed / specific recipient, resolve their own profile name directly
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT profile_name FROM prof.Profile_Owners WHERE PrfOwn_code = @grp";
            cmd.Parameters.Add(Param("@grp", effectiveGroupCode));
            var nameObj = await cmd.ExecuteScalarAsync(ct);
            groupOwnerName = nameObj?.ToString()?.Trim() ?? $"Owner #{effectiveGroupCode}";
        }
        else
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT po.profile_name,
                           ISNULL(po.ParentProfile_code, 0) AS parent_code,
                           ISNULL(parent.PrfOwn_code, 0)   AS resolved_grp,
                           ISNULL(parent.profile_name, '')  AS resolved_grp_name
                    FROM prof.Profile_Owners po
                    LEFT JOIN prof.Profile_Owners parent ON parent.PrfOwn_code = po.ParentProfile_code
                    WHERE po.PrfOwn_code = @grp";
                cmd.Parameters.Add(Param("@grp", groupOwnerCode));
                using var rdr = await cmd.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    int parentCode = rdr.GetInt32(1);
                    if (parentCode > 0 && parentCode != groupOwnerCode)
                    {
                        effectiveGroupCode = rdr.GetInt32(2) > 0 ? rdr.GetInt32(2) : parentCode;
                        groupOwnerName = rdr.IsDBNull(3) || string.IsNullOrWhiteSpace(rdr.GetString(3)) 
                            ? (rdr.IsDBNull(0) ? "" : rdr.GetString(0).Trim()) 
                            : rdr.GetString(3).Trim();
                    }
                    else
                    {
                        effectiveGroupCode = groupOwnerCode;
                        groupOwnerName = rdr.IsDBNull(0) ? "" : rdr.GetString(0).Trim();
                    }
                }
            }
        }

        // 1b. Check if rows exist in dbo.Profile_invoicing for effectiveGroupCode + month.
        // If not, auto-generate them seamlessly from company invoicing and marketing sources.
        // Auto-generation is only performed for active/unprocessed view, NOT for processedOnly.
        // IMPORTANT: use the same OR filter as the data query (prfgrp_own_code OR prfown_code)
        // to avoid false-zero when rows exist via prfown_code but prfgrp_own_code is NULL.
        if (!processedOnly)
        {
            int existingCount = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM dbo.Profile_invoicing
                    WHERE (prfgrp_own_code = @grp OR prfown_code = @grp)
                      AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
                cmd.Parameters.Add(Param("@grp", effectiveGroupCode));
                cmd.Parameters.Add(Param("@m", cleanMonth));
                existingCount = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
            }

            if (existingCount == 0)
            {
                try
                {
                    var saveReq = new ProfileInvoiceSaveRequest
                    {
                        GroupOwnerCode = effectiveGroupCode,
                        MonthYear      = cleanMonth,
                        InsertedBy     = "System"
                    };
                    await SaveAsync(saveReq, ct);
                }
                catch (Exception ex)
                {
                    // Non-fatal if calculation yielded no rows to save
                    System.Diagnostics.Debug.WriteLine($"Auto-generate profile invoices warning: {ex.Message}");
                }
            }
        }

        // 2. Fetch saved rows from dbo.Profile_invoicing
        // Sorted: prfown_code A, project_code A, interview_code A, charg_type_code A
        var savedRows = new List<(long Code, int? PrfownCode, int? ProjectCode, int? InterviewCode, int? ChargTypeCode, decimal? ChargedAmtUsd, decimal? TotalUsdCost, string? ResourceType, int InvoiceTo, bool IsIncluded, bool IsExecutive, decimal? ChargedAmtPkr, decimal? ExchangeRate, decimal? ShareAmount, bool ToBeDiscussed, bool IsProcessed, string? Shortcode, decimal? AppliedCharges, decimal? ActualCharges)>();
        using (var cmd = conn.CreateCommand())
        {
            string ownerFilter;
            if (processedOnly)
            {
                // Group owner sees all rows for the group, or their own rows
                ownerFilter = "(pi.prfgrp_own_code = @grp OR pi.prfown_code = @grp)";
            }
            else
            {
                ownerFilter = "(pi.prfgrp_own_code = @grp OR pi.prfown_code = @grp)";
            }
            string processedFilter = processedOnly ? "AND pi.is_processed = 1" : "";
            string discussedFilter = excludeToBeDiscussed ? "AND (pi.to_be_discussed = 0 OR pi.to_be_discussed IS NULL)" : "";

            cmd.CommandText = $@"
                SELECT pi.cmp_prof_invoice_code, pi.prfown_code, pi.project_code, pi.interview_code, pi.charg_type_code,
                       pi.charged_amt_usd, pi.total_usd_cost, pi.resource_type, pi.invoice_to,
                       CASE WHEN RTRIM(ISNULL(pi.resource_type, '')) IN ('JH', 'SP', 'DR') THEN ISNULL(pi.is_included, 0) ELSE ISNULL(pi.is_included, 1) END AS is_included,
                       CASE WHEN ISNULL(p.profile_type,'')='E' OR ISNULL(po.Profile_type,'')='E' THEN 1 ELSE 0 END AS is_executive,
                       pi.charged_amt_pkr, pi.exchange_rate, pi.share_amount,
                       ISNULL(pi.to_be_discussed, 0) AS to_be_discussed,
                       ISNULL(pi.is_processed, 0) AS is_processed,
                       pi.shortcode,
                       pi.applied_charges,
                       pi.actual_charges
                FROM dbo.Profile_invoicing pi
                LEFT JOIN mkt.Projects p ON p.project_code = pi.project_code
                LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = pi.prfown_code
                WHERE {ownerFilter} 
                  AND REPLACE(RTRIM(pi.invoice_month), '-', '') = @m
                  {processedFilter}
                  {discussedFilter}
                ORDER BY COALESCE(pi.prfown_code, 0) ASC,
                         COALESCE(pi.project_code, 0) ASC,
                         COALESCE(pi.interview_code, 0) ASC,
                         COALESCE(pi.charg_type_code, 0) ASC,
                         pi.cmp_prof_invoice_code ASC";
            cmd.Parameters.Add(Param("@grp", effectiveGroupCode));
            cmd.Parameters.Add(Param("@m", cleanMonth));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                savedRows.Add((
                    Convert.ToInt64(reader.GetValue(0)),
                    reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    reader.IsDBNull(6) ? null : Convert.ToDecimal(reader.GetValue(6)),
                    reader.IsDBNull(7) ? null : reader.GetString(7).Trim(),
                    reader.IsDBNull(8) ? 1 : reader.GetInt32(8),
                    Convert.ToBoolean(reader.GetValue(9)),
                    Convert.ToInt32(reader.GetValue(10)) == 1,
                    reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                    reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                    reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                    Convert.ToBoolean(reader.GetValue(14)),
                    Convert.ToBoolean(reader.GetValue(15)),
                    reader.IsDBNull(16) ? null : reader.GetString(16).Trim(),
                    reader.IsDBNull(17) ? null : (decimal?)Convert.ToDecimal(reader.GetValue(17)),
                    reader.IsDBNull(18) ? null : (decimal?)Convert.ToDecimal(reader.GetValue(18))
                ));
            }
        }

        // Lookups for Profile Owners
        var ownerCodes = savedRows.Where(r => r.PrfownCode.HasValue && r.PrfownCode.Value > 0).Select(r => r.PrfownCode!.Value).Distinct().ToList();
        if (effectiveGroupCode > 0 && !ownerCodes.Contains(effectiveGroupCode))
        {
            ownerCodes.Add(effectiveGroupCode);
        }
        var profileNames = new Dictionary<int, string>();
        var ownerProfileTypes = new Dictionary<int, string>();
        if (_cachedOwners != null)
        {
            foreach (var oc in ownerCodes)
            {
                if (_cachedOwners.TryGetValue(oc, out var oData))
                {
                    profileNames[oc] = oData.Name;
                    ownerProfileTypes[oc] = oData.ProfileType;
                }
            }
        }
        else if (ownerCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT PrfOwn_code, profile_name, ISNULL(Profile_type, '') FROM prof.Profile_Owners WHERE PrfOwn_code IN ({string.Join(",", ownerCodes)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                profileNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                ownerProfileTypes[reader.GetInt32(0)] = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim().ToUpperInvariant();
            }
        }

        // Lookups for Projects
        var projectCodes = savedRows.Where(r => r.ProjectCode.HasValue && r.ProjectCode.Value > 0).Select(r => r.ProjectCode!.Value).Distinct().ToList();
        var projects = new Dictionary<int, (string Name, string JobType, decimal Rate, string ProfileType, int StackCode, DateTime? OpenDate, DateTime? CloseDate, string SalaryRate, int BranchCode)>();
        if (projectCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT project_code, Proj_name, job_type, proj_rate, profile_type, stack_cde,
                       proj_opening_dte, proj_close_dte, salary_rate, branch_code
                FROM mkt.Projects
                WHERE project_code IN ({string.Join(",", projectCodes)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int pCode = reader.GetInt32(0);
                string pName = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                string jobType = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                decimal rate = reader.IsDBNull(3) ? 0 : reader.GetDecimal(3);
                string pType = reader.IsDBNull(4) ? "" : reader.GetString(4).Trim();
                int sCode = reader.IsDBNull(5) ? 0 : reader.GetInt32(5);
                DateTime? oDate = reader.IsDBNull(6) ? null : reader.GetDateTime(6);
                DateTime? cDate = reader.IsDBNull(7) ? null : reader.GetDateTime(7);
                string sRate = reader.IsDBNull(8) ? "" : reader.GetString(8).Trim();
                int bCode = reader.IsDBNull(9) ? 0 : reader.GetInt32(9);
                projects[pCode] = (pName, jobType, rate, pType, sCode, oDate, cDate, sRate, bCode);
            }
        }

        // Lookups for manual Total Actual and Applied overrides saved in dbo.Profile_invoicing
        // Specifically from the Job Holder (resource_type = 'JH') row!
        var manualActualOverrides = new Dictionary<int, decimal>();
        var manualAppliedOverrides = new Dictionary<int, decimal>();
        if (projectCodes.Count > 0)
        {
            using var cmdAct = conn.CreateCommand();
            cmdAct.CommandText = $@"
                SELECT project_code, actual_charges, applied_charges, resource_type
                FROM dbo.Profile_invoicing
                WHERE (prfgrp_own_code = @grp OR prfown_code = @grp)
                  AND REPLACE(RTRIM(invoice_month), '-', '') = @m
                  AND project_code IN ({string.Join(",", projectCodes)})
                  AND (actual_charges IS NOT NULL OR applied_charges IS NOT NULL)
                ORDER BY project_code, CASE WHEN resource_type = 'JH' THEN 1 WHEN resource_type = 'SL' THEN 2 ELSE 3 END";
            cmdAct.Parameters.Add(Param("@grp", effectiveGroupCode));
            cmdAct.Parameters.Add(Param("@m", cleanMonth));
            using var rdrAct = await cmdAct.ExecuteReaderAsync(ct);
            while (await rdrAct.ReadAsync(ct))
            {
                if (!rdrAct.IsDBNull(0))
                {
                    int pCode = rdrAct.GetInt32(0);
                    // Prioritize JH row because of ORDER BY
                    if (!manualActualOverrides.ContainsKey(pCode) && !rdrAct.IsDBNull(1))
                    {
                        manualActualOverrides[pCode] = Convert.ToDecimal(rdrAct.GetValue(1));
                    }
                    if (!manualAppliedOverrides.ContainsKey(pCode) && !rdrAct.IsDBNull(2))
                    {
                        manualAppliedOverrides[pCode] = Convert.ToDecimal(rdrAct.GetValue(2));
                    }
                }
            }
        }

        // Lookups for Stacks
        var stackCodes = projects.Values.Select(p => p.StackCode).Where(s => s > 0).Distinct().ToList();
        var stackNames = new Dictionary<int, string>();
        if (_cachedStacks != null)
        {
            foreach (var sc in stackCodes)
            {
                stackNames[sc] = _cachedStacks.TryGetValue(sc, out var sn) ? sn : "";
            }
        }
        else if (stackCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT stack_code, stack_name FROM setups.Stacks WHERE stack_code IN ({string.Join(",", stackCodes)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                stackNames[reader.GetInt32(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
            }
        }

        // Lookups for Company Branches (ForeignBranchCode = 5)
        string foreignBranchName = _cachedForeignBranchName ?? "Foreign Branch";

        // Lookups for Chargibility (resource_nature)
        var chargTypeCodes = savedRows.Where(r => r.ChargTypeCode.HasValue && r.ChargTypeCode.Value > 0).Select(r => r.ChargTypeCode!.Value).Distinct().ToList();
        var chargibilityNames = new Dictionary<int, string>();
        if (_cachedChargibility != null)
        {
            foreach (var cc in chargTypeCodes)
            {
                if (_cachedChargibility.TryGetValue(cc, out var cn))
                    chargibilityNames[cc] = cn;
            }
        }
        else if (chargTypeCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT charg_type_code, resource_nature FROM setups.Chargibility WHERE charg_type_code IN ({string.Join(",", chargTypeCodes)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int cCode = reader.GetInt32(0);
                string nature = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                if (!chargibilityNames.ContainsKey(cCode))
                {
                    chargibilityNames[cCode] = nature;
                }
            }
        }

        // Lookups for Days from mkt.project_invoicing (JH first, then SL fallback)
        var projectDays = new Dictionary<int, List<(string ResType, int ProDays, int MonthDays)>>();
        if (projectCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT project_code, resource_type, pro_rate_days, month_days
                FROM mkt.project_invoicing
                WHERE project_code IN ({string.Join(",", projectCodes)})
                  AND REPLACE(RTRIM(month_year), '-', '') = @m
                  AND resource_type IN ('JH', 'SL')";
            cmd.Parameters.Add(Param("@m", cleanMonth));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int pCode = reader.GetInt32(0);
                string rType = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim().ToUpperInvariant();
                int pDays = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                int mDays = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                if (!projectDays.TryGetValue(pCode, out var dList))
                {
                    dList = new List<(string ResType, int ProDays, int MonthDays)>();
                    projectDays[pCode] = dList;
                }
                dList.Add((rType, pDays, mDays));
            }
        }

        // Lookups for Interviews
        var interviewCodes = savedRows
            .Where(r => (!r.ProjectCode.HasValue || r.ProjectCode.Value == 0) && r.InterviewCode.HasValue && r.InterviewCode.Value > 0)
            .Select(r => r.InterviewCode!.Value)
            .Distinct()
            .ToList();
        var interviewInfo = new Dictionary<int, (string ProjName, string DateFormatted)>();
        if (interviewCodes.Count > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                SELECT im.interview_code, im.company_name, e.Full_name, id.entity_code, id.intv_datetime
                FROM mkt.interview_master im
                LEFT JOIN mkt.interview_detail id ON id.interview_code = im.interview_code
                LEFT JOIN hrms.entity e ON e.entity_code = id.entity_code
                WHERE im.interview_code IN ({string.Join(",", interviewCodes)})";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                int iCode = reader.GetInt32(0);
                string comp = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                string dev = "";
                if (!reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2)))
                {
                    dev = reader.GetString(2).Trim();
                }
                else if (!reader.IsDBNull(3))
                {
                    dev = reader.GetValue(3).ToString()?.Trim() ?? "";
                }
                string pName = (!string.IsNullOrEmpty(comp) || !string.IsNullOrEmpty(dev))
                    ? $"{comp}-{dev}"
                    : $"Interview-{iCode}";
                string dt = reader.IsDBNull(4)
                    ? ""
                    : reader.GetDateTime(4).ToString("dd-MMM-yy", System.Globalization.CultureInfo.InvariantCulture).ToUpperInvariant();
                interviewInfo[iCode] = (pName, dt);
            }
        }

        // Build result
        var result = new ProfileInvoiceExcelViewResult
        {
            GroupOwnerCode = effectiveGroupCode,
            GroupOwnerName = groupOwnerName,
            MonthYear = cleanMonth,
            IsFinalized = await IsMonthFinalizedAsync(cleanMonth, ct),
            TotalSavedRows = savedRows.Count
        };

        // 1. Group saved rows into Project Blocks
        // A project block contains all charge rows for a (PrfownCode, ProjectCode) pair (or (PrfownCode, InterviewCode) for standalone rows).
        var blocks = new List<(
            int CurOwn,
            int CurProj,
            int CurInt,
            string StackName,
            string ProjName,
            string ProfileOwner,
            string StartEndDate,
            List<(long Code, int? PrfownCode, int? ProjectCode, int? InterviewCode, int? ChargTypeCode, decimal? ChargedAmtUsd, decimal? TotalUsdCost, string? ResourceType, int InvoiceTo, bool IsIncluded, bool IsExecutive, decimal? ChargedAmtPkr, decimal? ExchangeRate, decimal? ShareAmount, bool ToBeDiscussed, bool IsProcessed, string? Shortcode, decimal? AppliedCharges, decimal? ActualCharges)> Rows
        )>();

        int curIdx = 0;
        int totalSavedCount = savedRows.Count;
        while (curIdx < totalSavedCount)
        {
            var curRow = savedRows[curIdx];
            int curOwn = curRow.PrfownCode ?? 0;
            int curProj = curRow.ProjectCode ?? 0;
            int curInt = curRow.InterviewCode ?? 0;

            var blockRows = new List<(long Code, int? PrfownCode, int? ProjectCode, int? InterviewCode, int? ChargTypeCode, decimal? ChargedAmtUsd, decimal? TotalUsdCost, string? ResourceType, int InvoiceTo, bool IsIncluded, bool IsExecutive, decimal? ChargedAmtPkr, decimal? ExchangeRate, decimal? ShareAmount, bool ToBeDiscussed, bool IsProcessed, string? Shortcode, decimal? AppliedCharges, decimal? ActualCharges)>();
            int endIdx = curIdx;
            for (int k = curIdx; k < totalSavedCount; k++)
            {
                var kRow = savedRows[k];
                int kOwn = kRow.PrfownCode ?? 0;
                int kProj = kRow.ProjectCode ?? 0;
                int kInt = kRow.InterviewCode ?? 0;

                if (kOwn != curOwn || kProj != curProj) break;
                if (curProj == 0 && kInt != curInt) break;

                blockRows.Add(kRow);
                endIdx = k;
            }

            string profileOwner = profileNames.TryGetValue(curOwn, out var poName) ? poName : "";
            string curProjName = "";
            string stackName = "";
            string startEndDt = "";

            if (curProj > 0 && projects.TryGetValue(curProj, out var pInfo))
            {
                curProjName = pInfo.Name ?? "";
                if (pInfo.StackCode > 0 && stackNames.TryGetValue(pInfo.StackCode, out var sName) && !string.IsNullOrWhiteSpace(sName))
                {
                    stackName = sName.Trim();
                }
            }
            else if (curProj == 0 && curInt > 0)
            {
                if (interviewInfo.TryGetValue(curInt, out var iInfo))
                {
                    curProjName = iInfo.ProjName;
                    startEndDt = iInfo.DateFormatted;
                }
                else
                {
                    curProjName = $"Interview-{curInt}";
                }
            }

            blocks.Add((curOwn, curProj, curInt, stackName, curProjName, profileOwner, startEndDt, blockRows));
            curIdx = endIdx + 1;
        }

        // 2. Order blocks:
        // owner (prfown_code) -> us owner ke projects (project_code asc) -> phir us owner ki interviews (interview_code asc) -> other expenses -> agla owner.
        // Stack heading rows / grouping removed.
        var orderedBlocks = blocks
            .OrderBy(b => b.CurOwn)
            .ThenBy(b => b.CurProj > 0 ? 0 : (b.CurInt > 0 ? 1 : 2))
            .ThenBy(b => b.CurProj)
            .ThenBy(b => b.CurInt)
            .ToList();

        decimal sumCost = 0;
        decimal sumActual = 0;
        decimal sumOther = 0;
        decimal sumAgreed = 0;
        int projectBlockCount = 0;
        int prevSingleOwn = -1;

        for (int bIdx = 0; bIdx < orderedBlocks.Count; bIdx++)
        {
            var block = orderedBlocks[bIdx];
            int curOwn = block.CurOwn;
            int curProj = block.CurProj;
            int curInt = block.CurInt;

            // Rizviz Share: project_code > 0 par JH rows ka sum(share_amount) (JH na ho to SL)
            decimal projShare = 0;
            bool isRizvizShareInc = false;
            var targetShareRows = new List<(long Code, int? PrfownCode, int? ProjectCode, int? InterviewCode, int? ChargTypeCode, decimal? ChargedAmtUsd, decimal? TotalUsdCost, string? ResourceType, int InvoiceTo, bool IsIncluded, bool IsExecutive, decimal? ChargedAmtPkr, decimal? ExchangeRate, decimal? ShareAmount, bool ToBeDiscussed, bool IsProcessed, string? Shortcode, decimal? AppliedCharges, decimal? ActualCharges)>();
            if (curProj > 0)
            {
                var jhRows = block.Rows.Where(r => string.Equals(r.ResourceType, "JH", StringComparison.OrdinalIgnoreCase)).ToList();
                targetShareRows = jhRows.Count > 0
                    ? jhRows
                    : block.Rows.Where(r => string.Equals(r.ResourceType, "SL", StringComparison.OrdinalIgnoreCase)).ToList();
                projShare = Math.Round(targetShareRows.Sum(r => r.ShareAmount ?? 0m), 0, MidpointRounding.AwayFromZero);
                isRizvizShareInc = targetShareRows.Any(r => r.Shortcode != null && r.Shortcode.Trim().StartsWith("RS:1", StringComparison.OrdinalIgnoreCase));
            }

            // Project total = sum(Round(total_usd_cost, 0)) + projShare
            // KAAM 1 Rule 4: Total Cost / Total USD sum par IsIncluded ka asar NA ho
            decimal projTotal = 0;
            foreach (var kRow in block.Rows)
            {
                decimal kFinal = Math.Round(kRow.TotalUsdCost ?? 0m, 0, MidpointRounding.AwayFromZero);
                projTotal += kFinal;
            }

            if (curProj > 0)
            {
                // Share project ke Total Cost mein jaye
                projTotal += projShare;
                sumCost += projTotal;
                projectBlockCount++;
            }

            string profileOwner = block.ProfileOwner;
            string ownerDisp = profileOwner;
            if (curProj == 0 && prevSingleOwn == curOwn)
            {
                ownerDisp = "";
            }

            string curProjName = block.ProjName;
            string curJobType = "";
            decimal curProjRate = 0;
            string curProfileType = "";
            int curStackCode = 0;
            DateTime? curOpenDate = null;
            DateTime? curCloseDate = null;
            string curSalaryRate = "";
            int curBranchCode = 0;

            if (curProj > 0 && projects.TryGetValue(curProj, out var pInfo))
            {
                curProjName = pInfo.Name;
                curJobType = pInfo.JobType;
                curProjRate = Math.Round(pInfo.Rate, 0, MidpointRounding.AwayFromZero);
                curProfileType = pInfo.ProfileType;
                curStackCode = pInfo.StackCode;
                curOpenDate = pInfo.OpenDate;
                curCloseDate = pInfo.CloseDate;
                curSalaryRate = pInfo.SalaryRate;
                curBranchCode = pInfo.BranchCode;
            }

            // Project Status
            string projStatus = "";
            if (curProj > 0)
            {
                if (!curOpenDate.HasValue && !curCloseDate.HasValue)
                    projStatus = "Tentative";
                else if (!curCloseDate.HasValue)
                    projStatus = "In-Progress";
                else
                    projStatus = "Closed";
            }

            // Salary Rate
            string salaryRateFormatted = "";
            if (curProj > 0 && !string.IsNullOrWhiteSpace(curSalaryRate))
            {
                string trimmed = curSalaryRate.Trim();
                if (decimal.TryParse(trimmed, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var salDec))
                {
                    salaryRateFormatted = Math.Round(salDec, 0, MidpointRounding.AwayFromZero).ToString("0");
                }
                else
                {
                    salaryRateFormatted = trimmed;
                }
            }

            // Dates
            string startEndDate = block.StartEndDate;
            if (curProj > 0)
            {
                if (curOpenDate.HasValue && curCloseDate.HasValue)
                    startEndDate = $"{curOpenDate.Value:dd-MMM-yy} / {curCloseDate.Value:dd-MMM-yy}";
                else if (curOpenDate.HasValue)
                    startEndDate = $"{curOpenDate.Value:dd-MMM-yy}";
                else if (curCloseDate.HasValue)
                    startEndDate = $" / {curCloseDate.Value:dd-MMM-yy}";
            }

            // 1. Profile Owner Nature (Name ke neeche jo show hota hai)
            // Strictly from: SELECT Profile_type FROM prof.Profile_Owners WHERE PrfOwn_code = :curOwn
            string ownerRawType = ownerProfileTypes.TryGetValue(curOwn, out var opt) ? opt.Trim().ToUpperInvariant() : "";
            string ownerNature = ownerRawType switch
            {
                "E" => "Executive",
                "C" => "Real",
                _ => ""
            };

            // 2. Project Nature (Last column: Nature (P))
            // Strictly from: mkt.Projects.profile_type for the project (curProj > 0)
            string projRawType = (curProj > 0 && !string.IsNullOrWhiteSpace(curProfileType))
                ? curProfileType.Trim().ToUpperInvariant()
                : "";
            string profileNature = projRawType switch
            {
                "E" => "Executive",
                "C" => "Real",
                _ => ""
            };

            // Handled From
            string handledFrom = (curProj > 0 && curBranchCode == ForeignBranchCode)
                ? foreignBranchName
                : "";

            bool projHasIncluded = block.Rows.Any(r => r.IsIncluded);
            bool projHeaderIncluded = true;

            // Days calculation & Actual Charges
            string hoursDays = "";
            int? pDays = null;
            int? mDays = null;
            decimal? actualCharges = null;
            decimal? projectApplied = null;
            if (curProj > 0)
            {
                if (projectDays.TryGetValue(curProj, out var allDaysList))
                {
                    var jhRows = allDaysList.Where(d => d.ResType == "JH").ToList();
                    var targetDays = jhRows.Count > 0 ? jhRows : allDaysList.Where(d => d.ResType == "SL").ToList();

                    int proDays = targetDays.Sum(d => d.ProDays);
                    int monthDays = targetDays.Count > 0 ? targetDays.Max(d => d.MonthDays) : 0;

                    if (targetDays.Count > 0 && monthDays > 0)
                    {
                        hoursDays = $"{proDays}/{monthDays}";
                        pDays = proDays;
                        mDays = monthDays;
                        if (curProjRate > 0)
                        {
                            decimal act = Math.Round(curProjRate / (decimal)monthDays * (decimal)proDays, 0, MidpointRounding.AwayFromZero);
                            actualCharges = act;
                        }
                    }
                    else if (curProjRate > 0)
                    {
                        actualCharges = curProjRate;
                    }
                }
                else if (curProjRate > 0)
                {
                    actualCharges = curProjRate;
                }

                // Point 2 Rule:
                // Check if this project already has saved applied/actual in dbo.Profile_invoicing
                bool hasSavedApplied = manualAppliedOverrides.TryGetValue(curProj, out var manApp);
                bool hasSavedActual = manualActualOverrides.TryGetValue(curProj, out var manAct);

                // Applied Charges: strictly takes saved applied_charges (manApp) if saved,
                // otherwise falls back to agreed rate (curProjRate). NEVER impacted by actualCharges.
                if (hasSavedApplied)
                {
                    projectApplied = manApp;
                }
                else
                {
                    projectApplied = curProjRate > 0 ? curProjRate : null;
                }

                // Actual Charges: if user manually edited & saved actual_charges (hasSavedActual),
                // forcefully use whatever is saved in actual_charges (manAct) without any alteration.
                if (hasSavedActual)
                {
                    actualCharges = manAct;
                }
                else if (hasSavedApplied)
                {
                    // If only applied was saved, actual charges follows applied (or prorated applied if proDays/monthDays exist)
                    if (pDays.HasValue && mDays.HasValue && mDays.Value > 0)
                    {
                        actualCharges = Math.Round(manApp / (decimal)mDays.Value * (decimal)pDays.Value, 0, MidpointRounding.AwayFromZero);
                    }
                    else
                    {
                        actualCharges = manApp;
                    }
                }
                else
                {
                    // Neither saved: fallback to agreed rate (prorated if days exist)
                    if (pDays.HasValue && mDays.HasValue && mDays.Value > 0 && curProjRate > 0)
                    {
                        actualCharges = Math.Round(curProjRate / (decimal)mDays.Value * (decimal)pDays.Value, 0, MidpointRounding.AwayFromZero);
                    }
                    else
                    {
                        actualCharges = curProjRate > 0 ? curProjRate : null;
                    }
                }

                if (actualCharges.HasValue)
                {
                    sumActual += actualCharges.Value;
                }
            }

            // If curProj > 0, output Project Header Row
            if (curProj > 0)
            {
                    // KAAM 1 Rule 4: Total Agreed (H) par IsIncluded ka koi asar NA ho
                    if (curProjRate > 0)
                    {
                        sumAgreed += curProjRate;
                    }

                    result.Rows.Add(new ProfileInvoiceExcelViewRowDto
                    {
                        RowType = "ProjectHeader",
                        IsIncluded = projHeaderIncluded,
                        IsExecutive = string.Equals(curProfileType?.Trim(), "E", StringComparison.OrdinalIgnoreCase),
                        ProfileOwner = ownerDisp,
                        ProjectCode = curProj,
                        ProjectName = curProjName,
                        TotalCost = projTotal,
                        AgreedRate = curProjRate,
                        AppliedCharges = projectApplied,
                        HoursDays = hoursDays,
                        ProDays = pDays,
                    MonthDays = mDays,
                    ActualCharges = actualCharges,
                    SalaryRate = salaryRateFormatted,
                    StartEndDate = startEndDate,
                    ProjStatus = projStatus,
                    Stack = block.StackName,
                    BranchCode = curBranchCode,
                    IsForeign = (curBranchCode == ForeignBranchCode),
                    JobType = curJobType,
                    ProfileNature = profileNature,
                    OwnerNature = ownerNature,
                    HandledFrom = handledFrom,
                    ToBeDiscussed = block.Rows.Any(r => r.ToBeDiscussed),
                    IsToBeDiscussed = block.Rows.Any(r => r.ToBeDiscussed),
                    IsProcessed = block.Rows.All(r => r.IsProcessed),
                    ChildInvoiceCodes = block.Rows.Select(r => r.Code).ToList()
                });
            }

            // Find index of the last JH row (or last SL row) for inserting Rizviz Share detail row
            int lastShareTargetIdx = -1;
            if (curProj > 0 && projShare > 0)
            {
                for (int i = block.Rows.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(block.Rows[i].ResourceType, "JH", StringComparison.OrdinalIgnoreCase))
                    {
                        lastShareTargetIdx = i;
                        break;
                    }
                }
                if (lastShareTargetIdx == -1)
                {
                    for (int i = block.Rows.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(block.Rows[i].ResourceType, "SL", StringComparison.OrdinalIgnoreCase))
                        {
                            lastShareTargetIdx = i;
                            break;
                        }
                    }
                }
            }

            // Detail rows loop
            for (int rIdx = 0; rIdx < block.Rows.Count; rIdx++)
            {
                var dRow = block.Rows[rIdx];
                // Final USD = Round(total_usd_cost, 0), charged_amt_usd nahi. Other Charge bhi isi se.
                decimal finalUsd = Math.Round(dRow.TotalUsdCost ?? 0m, 0, MidpointRounding.AwayFromZero);

                string resType = dRow.ResourceType?.Trim().ToUpperInvariant() ?? "";
                string serviceHead = "";
                bool isOther = true;

                switch (resType)
                {
                    case "JH":
                        serviceHead = "Job Holder";
                        isOther = false;
                        break;
                    case "SP":
                        serviceHead = "Support Provider";
                        isOther = false;
                        break;
                    case "SL":
                        serviceHead = "Special";
                        isOther = true;
                        break;
                    case "DR":
                        serviceHead = "Second Resource";
                        isOther = true;
                        break;
                    case "BB":
                        serviceHead = "BD-Commission";
                        isOther = true;
                        break;
                    case "BE":
                        serviceHead = "BD Recurr. Comm. - EXE";
                        isOther = true;
                        break;
                    case "BR":
                        serviceHead = "BD Recurr. Comm. - REG";
                        isOther = true;
                        break;
                    case "I1":
                        serviceHead = "Interview Commission - 1st";
                        isOther = true;
                        break;
                    case "J1":
                        serviceHead = "Interview Commission - 2nd";
                        isOther = true;
                        break;
                    case "X1":
                        serviceHead = "DEV Recurr. Comm.";
                        isOther = true;
                        break;
                    case "TZ":
                        serviceHead = "TimeZone Allowance";
                        isOther = true;
                        break;
                    case "BO":
                        serviceHead = "Bonus";
                        isOther = true;
                        break;
                    case "TL":
                        serviceHead = "TL-Allounce";
                        isOther = true;
                        break;
                    case "BS":
                        serviceHead = "DEV/Marketing";
                        isOther = true;
                        break;
                    case "IT":
                        serviceHead = "Interview";
                        isOther = true;
                        break;
                    case "OE":
                        serviceHead = "";
                        isOther = true;
                        break;
                    default:
                        serviceHead = "";
                        break;
                }

                if (string.IsNullOrEmpty(serviceHead))
                {
                    isOther = true;
                    if (dRow.ChargTypeCode.HasValue && chargibilityNames.TryGetValue(dRow.ChargTypeCode.Value, out var cName))
                    {
                        serviceHead = cName;
                    }
                }

                // PB rule: Company projects (profile_type = 'C') exclude Other Charge.
                // Executive projects (profile_type = 'E') DO have Other charges included (Bonus, BD Recurr, DEV Recurr, etc.)
                if (curProj > 0 && string.Equals(curProfileType?.Trim(), "C", StringComparison.OrdinalIgnoreCase))
                {
                    isOther = false;
                }

                bool isDefaultUncheckedHead = string.Equals(resType, "JH", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resType, "SP", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(resType, "DR", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(serviceHead, "Job Holder", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(serviceHead, "Support Provider", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(serviceHead, "Second Resource", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(serviceHead, "Support", StringComparison.OrdinalIgnoreCase);

                bool rowInc = dRow.IsIncluded;
                bool isRowOther = (isOther || isDefaultUncheckedHead) && rowInc;

                decimal rowOtherAmt = dRow.ChargedAmtUsd.HasValue
                    ? Math.Round(Math.Max(0, dRow.ChargedAmtUsd.Value - (dRow.ShareAmount ?? 0m)), 0, MidpointRounding.AwayFromZero)
                    : finalUsd;

                if (isRowOther && rowInc)
                {
                    sumOther += rowOtherAmt;
                }

                if (curProj > 0)
                {
                    result.Rows.Add(new ProfileInvoiceExcelViewRowDto
                    {
                        RowType = "Detail",
                        CmpProfInvoiceCode = dRow.Code,
                        IsIncluded = rowInc,
                        IsExecutive = dRow.IsExecutive,
                        BranchCode = curBranchCode,
                        IsForeign = (curBranchCode == ForeignBranchCode),
                        ServiceHead = serviceHead,
                        FinalUsd = finalUsd,
                        ChargedAmtUsd = dRow.ChargedAmtUsd ?? (dRow.TotalUsdCost + (dRow.ShareAmount ?? 0m)),
                        AppliedCharges = (string.Equals(serviceHead, "Job Holder", StringComparison.OrdinalIgnoreCase)) ? projectApplied : null,
                        ActualCharges = (string.Equals(serviceHead, "Job Holder", StringComparison.OrdinalIgnoreCase)) ? actualCharges : null,
                        OtherCharge = isRowOther ? rowOtherAmt : null,
                        ChargedAmtPkr = isRowOther ? dRow.ChargedAmtPkr : null,
                        ExchangeRate = isRowOther ? dRow.ExchangeRate : null,
                        ShareAmount = isRowOther ? dRow.ShareAmount : null,
                        ToBeDiscussed = dRow.ToBeDiscussed,
                        IsToBeDiscussed = dRow.ToBeDiscussed,
                        IsProcessed = dRow.IsProcessed,
                        ChildInvoiceCodes = new List<long> { dRow.Code }
                    });

                    // Ek alag "Rizviz Share" detail row aakhri JH (ya SL) row ke baad, sirf share>0.
                    // Share project ke Total Cost mein jaye. Agar IsIncluded == true ho to Other Charge aur sumOther mein bhi jaye.
                    if (projShare > 0 && rIdx == lastShareTargetIdx)
                    {
                        if (isRizvizShareInc)
                        {
                            sumOther += projShare;
                        }

                        result.Rows.Add(new ProfileInvoiceExcelViewRowDto
                        {
                            RowType = "Detail",
                            CmpProfInvoiceCode = -curProj, // Assign non-null negative ID for unique UI identification
                            IsIncluded = isRizvizShareInc, // Persisted state from JH row's shortcode
                            IsExecutive = string.Equals(curProfileType?.Trim(), "E", StringComparison.OrdinalIgnoreCase),
                            BranchCode = curBranchCode,
                            IsForeign = (curBranchCode == ForeignBranchCode),
                            ServiceHead = "Rizviz Share",
                            FinalUsd = projShare,
                            OtherCharge = isRizvizShareInc ? projShare : null,
                            ChargedAmtPkr = null,
                            ExchangeRate = null,
                            ShareAmount = null,
                            ToBeDiscussed = targetShareRows.Any(r => r.ToBeDiscussed),
                            IsToBeDiscussed = targetShareRows.Any(r => r.ToBeDiscussed),
                            IsProcessed = targetShareRows.Count > 0 && targetShareRows.All(r => r.IsProcessed),
                            ChildInvoiceCodes = targetShareRows.Select(r => r.Code).ToList()
                        });
                    }
                }
                else
                {
                    decimal standaloneOtherAmt = dRow.ChargedAmtUsd.HasValue
                        ? Math.Round(Math.Max(0, dRow.ChargedAmtUsd.Value - (dRow.ShareAmount ?? 0m)), 0, MidpointRounding.AwayFromZero)
                        : finalUsd;

                    if (isOther && dRow.IsIncluded)
                    {
                        sumOther += standaloneOtherAmt;
                    }

                    // Standalone row (curProj == 0)
                    // KAAM 1 Rule 4: Total Cost / Total USD par IsIncluded ka koi asar NA ho
                    sumCost += finalUsd;
                    result.Rows.Add(new ProfileInvoiceExcelViewRowDto
                    {
                        RowType = "Standalone",
                        CmpProfInvoiceCode = dRow.Code,
                        IsIncluded = dRow.IsIncluded,
                        IsExecutive = dRow.IsExecutive,
                        BranchCode = curBranchCode,
                        IsForeign = (curBranchCode == ForeignBranchCode),
                        ProfileOwner = ownerDisp,
                        ProjectName = curProjName,
                        ServiceHead = serviceHead,
                        FinalUsd = finalUsd,
                        ChargedAmtUsd = dRow.ChargedAmtUsd ?? (dRow.TotalUsdCost + (dRow.ShareAmount ?? 0m)),
                        TotalCost = finalUsd,
                        AppliedCharges = dRow.AppliedCharges,
                        ActualCharges = dRow.ActualCharges,
                        OtherCharge = (isOther && dRow.IsIncluded) ? standaloneOtherAmt : null,
                        ChargedAmtPkr = (isOther && dRow.IsIncluded) ? dRow.ChargedAmtPkr : null,
                        ExchangeRate = (isOther && dRow.IsIncluded) ? dRow.ExchangeRate : null,
                        ShareAmount = (isOther && dRow.IsIncluded) ? dRow.ShareAmount : null,
                        StartEndDate = startEndDate,
                        ProfileNature = profileNature,
                        OwnerNature = ownerNature,
                        ToBeDiscussed = dRow.ToBeDiscussed,
                        IsToBeDiscussed = dRow.ToBeDiscussed,
                        IsProcessed = dRow.IsProcessed,
                        ChildInvoiceCodes = new List<long> { dRow.Code }
                    });
                    ownerDisp = "";
                }
            }

            // Blank row separator:
            // Blank row after every project; for interviews/standalone, blank row only when run ends
            if (curProj > 0)
            {
                result.Rows.Add(new ProfileInvoiceExcelViewRowDto { RowType = "Blank" });
                prevSingleOwn = -1;
            }
            else
            {
                prevSingleOwn = curOwn;
                bool isLastInRun = (bIdx == orderedBlocks.Count - 1)
                    || (orderedBlocks[bIdx + 1].CurOwn != curOwn)
                    || (orderedBlocks[bIdx + 1].CurProj > 0);
                if (isLastInRun)
                {
                    result.Rows.Add(new ProfileInvoiceExcelViewRowDto { RowType = "Blank" });
                    prevSingleOwn = -1;
                }
            }
        }

        result.TotalCostSum = sumCost;
        result.ActualChargesSum = sumActual;
        result.OtherChargeSum = sumOther;
        result.TotalInvoice = sumActual + sumOther;
        result.AgreedRateSum = sumAgreed;
        result.FinalUsdSum = sumCost;
        result.TotalProjectBlocks = projectBlockCount;

        return result;
    }

    public Task<byte[]> GetExcelDownloadAsync(
        int groupOwnerCode, string monthYear, CancellationToken ct = default)
        => GetExcelDownloadAsync(groupOwnerCode, monthYear, false, false, null, false, ct);

    public Task<byte[]> GetExcelDownloadAsync(
        int groupOwnerCode, string monthYear, bool processedOnly, int? specificOwnerCode = null, CancellationToken ct = default)
        => GetExcelDownloadAsync(groupOwnerCode, monthYear, processedOnly, false, specificOwnerCode, false, ct);

    public Task<byte[]> GetExcelDownloadAsync(
        int groupOwnerCode, string monthYear, bool processedOnly, bool excludeToBeDiscussed, int? specificOwnerCode = null, CancellationToken ct = default)
        => GetExcelDownloadAsync(groupOwnerCode, monthYear, processedOnly, excludeToBeDiscussed, specificOwnerCode, false, ct);

    public async Task<byte[]> GetExcelDownloadAsync(
        int groupOwnerCode, string monthYear, bool processedOnly, bool excludeToBeDiscussed, int? specificOwnerCode = null, bool withTotalCost = false, CancellationToken ct = default)
    {
        var view = await GetExcelViewAsync(groupOwnerCode, monthYear, processedOnly, specificOwnerCode, ct, excludeToBeDiscussed);

        // ── Sheet name: "Invoice SEP-26" style (insert hyphen before 2-digit year) ──
        string sheetName = "Invoice " + System.Text.RegularExpressions.Regex.Replace(
            view.MonthYear, @"^([A-Z]+)(\d{2})$", "$1-$2");

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(sheetName);

        // ── Global defaults: Arial 10, no gridlines, freeze panes ────────────────
        ws.Style.Font.FontName = "Arial";
        ws.Style.Font.FontSize = 10;
        ws.ShowGridLines = false;
        ws.SheetView.Freeze(4, withTotalCost ? 5 : 4);

        const string numFmt = "#,##0.00;(#,##0.00);-";
        const string redColor  = "FF0000";
        const string navyColor = "1F3864";
        const string lightBlue = "DDEBF7";
        const string white     = "FFFFFF";

        // Column widths
        if (withTotalCost)
        {
            ws.Column(1).Width  = 24; // Profile Owner
            ws.Column(2).Width  = 13; // Project Code
            ws.Column(3).Width  = 16; // Stack
            ws.Column(4).Width  = 28; // Project Name
            ws.Column(5).Width  = 20; // Service Head
            ws.Column(6).Width  = 14; // Total Cost
            ws.Column(7).Width  = 12; // Agreed Rate
            ws.Column(8).Width  = 12; // Hours/Days
            ws.Column(9).Width  = 15; // Actual Charges
            ws.Column(10).Width = 13; // Other Charge
            ws.Column(11).Width = 10; // Include
            ws.Column(12).Width = 12; // Salary Rate
            ws.Column(13).Width = 24; // Start Date / End Date
            ws.Column(14).Width = 13; // Proj Status
            ws.Column(15).Width = 10; // Job Type
            ws.Column(16).Width = 15; // Profile Nature
            ws.Column(17).Width = 26; // Handled From
        }
        else
        {
            ws.Column(1).Width  = 24; // Profile Owner
            ws.Column(2).Width  = 13; // Project Code
            ws.Column(3).Width  = 16; // Stack
            ws.Column(4).Width  = 28; // Project Name
            ws.Column(5).Width  = 20; // Service Head
            ws.Column(6).Width  = 12; // Agreed Rate
            ws.Column(7).Width  = 12; // Hours/Days
            ws.Column(8).Width  = 15; // Actual Charges
            ws.Column(9).Width  = 13; // Other Charge
            ws.Column(10).Width = 10; // Include
            ws.Column(11).Width = 12; // Salary Rate
            ws.Column(12).Width = 24; // Start Date / End Date
            ws.Column(13).Width = 13; // Proj Status
            ws.Column(14).Width = 10; // Job Type
            ws.Column(15).Width = 15; // Profile Nature
            ws.Column(16).Width = 26; // Handled From
        }

        // ── Helper: apply base font across a cell ────────────────────────────────
        static void ApplyBase(IXLCell c, bool bold = false, string? color = null)
        {
            c.Style.Font.FontName = "Arial";
            c.Style.Font.FontSize = 10;
            c.Style.Font.Bold = bold;
            if (color != null) c.Style.Font.FontColor = XLColor.FromHtml(color);
        }

        int lastRow = Math.Max(5, 4 + view.Rows.Count);

        // ── Row 1: metadata & live formulas ───────────────────────
        var c1A = ws.Cell(1, 1);
        c1A.Value = $"Profile Group Owner : {view.GroupOwnerName}";
        ApplyBase(c1A, bold: true);

        if (withTotalCost)
        {
            var c1E = ws.Cell(1, 5);
            c1E.Value = "Total Cost";
            ApplyBase(c1E, bold: true);

            var c1F = ws.Cell(1, 6);
            c1F.FormulaA1 = "ROUND(F3, 0)";
            ApplyBase(c1F, bold: true, color: redColor);
            c1F.Style.NumberFormat.Format = numFmt;

            var c1H = ws.Cell(1, 8);
            c1H.Value = "Total Invoice";
            ApplyBase(c1H, bold: true);

            var c1I = ws.Cell(1, 9);
            c1I.Value = "USD";
            ApplyBase(c1I, bold: true);

            var c1J = ws.Cell(1, 10);
            c1J.FormulaA1 = "ROUND(I3 + J3, 0)";
            ApplyBase(c1J, bold: true, color: redColor);
            c1J.Style.NumberFormat.Format = numFmt;
        }
        else
        {
            var c1G = ws.Cell(1, 7);
            c1G.Value = "Total Invoice";
            ApplyBase(c1G, bold: true);

            var c1H = ws.Cell(1, 8);
            c1H.Value = "USD";
            ApplyBase(c1H, bold: true);

            var c1I = ws.Cell(1, 9);
            c1I.FormulaA1 = "ROUND(H3 + I3, 0)";
            ApplyBase(c1I, bold: true, color: redColor);
            c1I.Style.NumberFormat.Format = numFmt;
        }

        // ── Row 2: month ────────────────────────────────────────────────────────
        var c2A = ws.Cell(2, 1);
        string monthDisplay = System.Text.RegularExpressions.Regex.Replace(
            view.MonthYear, @"^([A-Z]+)(\d{2})$", "$1-$2");
        c2A.Value = $"Month/Year : {monthDisplay}";
        ApplyBase(c2A, bold: true);

        // ── Row 3: totals with live SUMIF formulas ───
        if (withTotalCost)
        {
            var c3E = ws.Cell(3, 5);
            c3E.Value = "Sum";
            ApplyBase(c3E, bold: true);

            var c3F = ws.Cell(3, 6);
            c3F.FormulaA1 = $"SUM(F5:F{lastRow})";
            ApplyBase(c3F, bold: true, color: redColor);
            c3F.Style.NumberFormat.Format = numFmt;

            var c3H = ws.Cell(3, 8);
            c3H.Value = "Sum";
            ApplyBase(c3H, bold: true);

            var c3I = ws.Cell(3, 9);
            c3I.FormulaA1 = $"SUM(I5:I{lastRow})";
            ApplyBase(c3I, bold: true, color: redColor);
            c3I.Style.NumberFormat.Format = numFmt;

            var c3J = ws.Cell(3, 10);
            c3J.FormulaA1 = $"SUMIF(K5:K{lastRow}, 1, J5:J{lastRow})";
            ApplyBase(c3J, bold: true, color: redColor);
            c3J.Style.NumberFormat.Format = numFmt;
        }
        else
        {
            var c3G = ws.Cell(3, 7);
            c3G.Value = "Sum";
            ApplyBase(c3G, bold: true);

            var c3H = ws.Cell(3, 8);
            c3H.FormulaA1 = $"SUM(H5:H{lastRow})";
            ApplyBase(c3H, bold: true, color: redColor);
            c3H.Style.NumberFormat.Format = numFmt;

            var c3I = ws.Cell(3, 9);
            c3I.FormulaA1 = $"SUMIF(J5:J{lastRow}, 1, I5:I{lastRow})";
            ApplyBase(c3I, bold: true, color: redColor);
            c3I.Style.NumberFormat.Format = numFmt;
        }

        // ── Row 4: column header row ───
        string[] headers = withTotalCost
            ? new[] {
                "Profile Owner", "Project Code", "Stack", "Project Name", "Service Head",
                "Total Cost", "Agreed Rate", "Hours/Days", "Actual Charges", "Other Charge", "Include",
                "Salary Rate", "Start Date / End Date", "Proj. Status",
                "Job Type", "Profile Nature", "Handled From"
              }
            : new[] {
                "Profile Owner", "Project Code", "Stack", "Project Name", "Service Head",
                "Agreed Rate", "Hours/Days", "Actual Charges", "Other Charge", "Include",
                "Salary Rate", "Start Date / End Date", "Proj. Status",
                "Job Type", "Profile Nature", "Handled From"
              };

        for (int col = 1; col <= headers.Length; col++)
        {
            var ch = ws.Cell(4, col);
            ch.Value = headers[col - 1];
            ch.Style.Font.FontName  = "Arial";
            ch.Style.Font.FontSize  = 10;
            ch.Style.Font.Bold      = true;
            ch.Style.Font.FontColor = XLColor.FromHtml(white);
            ch.Style.Fill.BackgroundColor = XLColor.FromHtml(navyColor);
            ch.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ch.Style.Alignment.Vertical   = XLAlignmentVerticalValues.Center;
        }

        int otherCol = withTotalCost ? 10 : 9;

        // Helper to apply row-level formulas for Other Charge (PKR to USD)
        void ApplyOtherChargeFormula(int rowNum, ProfileInvoiceExcelViewRowDto rowDto)
        {
            if (rowDto.IsIncluded != true)
            {
                return;
            }

            bool hasPkrAndRate = rowDto.ChargedAmtPkr.HasValue && rowDto.ChargedAmtPkr.Value != 0 && rowDto.ExchangeRate.HasValue && rowDto.ExchangeRate.Value > 0;

            if (hasPkrAndRate)
            {
                string pkr = rowDto.ChargedAmtPkr!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string rate = rowDto.ExchangeRate!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                ws.Cell(rowNum, otherCol).FormulaA1 = $"ROUND({pkr} / {rate}, 0)";
                ws.Cell(rowNum, otherCol).Style.Font.FontColor = XLColor.FromHtml(redColor);
                ws.Cell(rowNum, otherCol).Style.NumberFormat.Format = numFmt;
            }
            else if (rowDto.OtherCharge.HasValue && rowDto.OtherCharge.Value > 0)
            {
                ws.Cell(rowNum, otherCol).SetValue(rowDto.OtherCharge.Value);
                ws.Cell(rowNum, otherCol).Style.Font.FontColor = XLColor.FromHtml(redColor);
                ws.Cell(rowNum, otherCol).Style.NumberFormat.Format = numFmt;
            }
            else if (rowDto.FinalUsd.HasValue && rowDto.FinalUsd.Value > 0)
            {
                ws.Cell(rowNum, otherCol).SetValue(rowDto.FinalUsd.Value);
                ws.Cell(rowNum, otherCol).Style.Font.FontColor = XLColor.FromHtml(redColor);
                ws.Cell(rowNum, otherCol).Style.NumberFormat.Format = numFmt;
            }
        }

        // ── Data rows ────────────────────────────────────────────────────────────
        int currentRow = 5;
        foreach (var r in view.Rows)
        {
            if (r.RowType == "Blank")
            {
                currentRow++;
                continue;
            }

            bool isHeader = r.RowType == "ProjectHeader";

            int incCol = withTotalCost ? 11 : 10;
            if (r.IsIncluded == true)
            {
                ws.Cell(currentRow, incCol).SetValue(1);
                ws.Cell(currentRow, incCol).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                ws.Cell(currentRow, incCol).Style.NumberFormat.Format = "0";
            }

            if (withTotalCost)
            {
                if (isHeader)
                {
                    if (!string.IsNullOrEmpty(r.ProfileOwner)) ws.Cell(currentRow, 1).SetValue(r.ProfileOwner);
                    if (r.ProjectCode.HasValue && r.ProjectCode.Value > 0)
                    {
                        ws.Cell(currentRow, 2).SetValue(r.ProjectCode.Value);
                        ws.Cell(currentRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.Stack))
                    {
                        ws.Cell(currentRow, 3).SetValue(r.Stack);
                        ws.Cell(currentRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProjectName))   ws.Cell(currentRow, 4).SetValue(r.ProjectName);
                    if (r.TotalCost.HasValue)
                    {
                        ws.Cell(currentRow, 6).SetValue(r.TotalCost.Value);
                        ws.Cell(currentRow, 6).Style.NumberFormat.Format = numFmt;
                    }
                    if (r.AgreedRate.HasValue)
                    {
                        ws.Cell(currentRow, 7).SetValue(r.AgreedRate.Value);
                        ws.Cell(currentRow, 7).Style.NumberFormat.Format = numFmt;
                    }
                    if (!string.IsNullOrEmpty(r.HoursDays))
                    {
                        ws.Cell(currentRow, 8).SetValue(r.HoursDays);
                        ws.Cell(currentRow, 8).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }

                    if (r.IsIncluded != false)
                    {
                        if (r.ActualCharges.HasValue)
                        {
                            ws.Cell(currentRow, 9).SetValue(r.ActualCharges.Value);
                            ws.Cell(currentRow, 9).Style.Font.FontColor = XLColor.FromHtml(redColor);
                            ws.Cell(currentRow, 9).Style.NumberFormat.Format = numFmt;
                        }
                    }

                    if (!string.IsNullOrEmpty(r.SalaryRate))
                    {
                        ws.Cell(currentRow, 12).SetValue(r.SalaryRate);
                        ws.Cell(currentRow, 12).Style.NumberFormat.Format = numFmt;
                    }
                    if (!string.IsNullOrEmpty(r.StartEndDate))
                    {
                        ws.Cell(currentRow, 13).SetValue(r.StartEndDate);
                        ws.Cell(currentRow, 13).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 16).SetValue(r.ProfileNature);
                    if (!string.IsNullOrEmpty(r.ProjStatus))  ws.Cell(currentRow, 14).SetValue(r.ProjStatus);
                    if (!string.IsNullOrEmpty(r.JobType))     ws.Cell(currentRow, 15).SetValue(r.JobType);
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 16).SetValue(r.ProfileNature);
                    if (!string.IsNullOrEmpty(r.HandledFrom)) ws.Cell(currentRow, 17).SetValue(r.HandledFrom);
                }
                else if (r.RowType == "Detail")
                {
                    if (!string.IsNullOrEmpty(r.ServiceHead)) ws.Cell(currentRow, 5).SetValue(r.ServiceHead);
                    ApplyOtherChargeFormula(currentRow, r);
                }
                else if (r.RowType == "Standalone")
                {
                    if (!string.IsNullOrEmpty(r.ProfileOwner)) ws.Cell(currentRow, 1).SetValue(r.ProfileOwner);
                    if (!string.IsNullOrEmpty(r.Stack)) ws.Cell(currentRow, 3).SetValue(r.Stack);
                    if (!string.IsNullOrEmpty(r.ProjectName))   ws.Cell(currentRow, 4).SetValue(r.ProjectName);
                    if (!string.IsNullOrEmpty(r.ServiceHead)) ws.Cell(currentRow, 5).SetValue(r.ServiceHead);
                    if (r.TotalCost.HasValue)
                    {
                        ws.Cell(currentRow, 6).SetValue(r.TotalCost.Value);
                        ws.Cell(currentRow, 6).Style.NumberFormat.Format = numFmt;
                    }
                    ApplyOtherChargeFormula(currentRow, r);
                    if (!string.IsNullOrEmpty(r.StartEndDate))
                    {
                        ws.Cell(currentRow, 13).SetValue(r.StartEndDate);
                        ws.Cell(currentRow, 13).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 16).SetValue(r.ProfileNature);
                }
            }
            else
            {
                if (isHeader)
                {
                    if (!string.IsNullOrEmpty(r.ProfileOwner)) ws.Cell(currentRow, 1).SetValue(r.ProfileOwner);
                    if (r.ProjectCode.HasValue && r.ProjectCode.Value > 0)
                    {
                        ws.Cell(currentRow, 2).SetValue(r.ProjectCode.Value);
                        ws.Cell(currentRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.Stack))
                    {
                        ws.Cell(currentRow, 3).SetValue(r.Stack);
                        ws.Cell(currentRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProjectName))   ws.Cell(currentRow, 4).SetValue(r.ProjectName);
                    if (r.AgreedRate.HasValue)
                    {
                        ws.Cell(currentRow, 6).SetValue(r.AgreedRate.Value);
                        ws.Cell(currentRow, 6).Style.NumberFormat.Format = numFmt;
                    }
                    if (!string.IsNullOrEmpty(r.HoursDays))
                    {
                        ws.Cell(currentRow, 7).SetValue(r.HoursDays);
                        ws.Cell(currentRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }

                    if (r.IsIncluded != false)
                    {
                        if (r.ActualCharges.HasValue)
                        {
                            ws.Cell(currentRow, 8).SetValue(r.ActualCharges.Value);
                            ws.Cell(currentRow, 8).Style.Font.FontColor = XLColor.FromHtml(redColor);
                            ws.Cell(currentRow, 8).Style.NumberFormat.Format = numFmt;
                        }
                    }

                    if (!string.IsNullOrEmpty(r.SalaryRate))
                    {
                        ws.Cell(currentRow, 11).SetValue(r.SalaryRate);
                        ws.Cell(currentRow, 11).Style.NumberFormat.Format = numFmt;
                    }
                    if (!string.IsNullOrEmpty(r.StartEndDate))
                    {
                        ws.Cell(currentRow, 12).SetValue(r.StartEndDate);
                        ws.Cell(currentRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 15).SetValue(r.ProfileNature);
                    if (!string.IsNullOrEmpty(r.ProjStatus))  ws.Cell(currentRow, 13).SetValue(r.ProjStatus);
                    if (!string.IsNullOrEmpty(r.JobType))     ws.Cell(currentRow, 14).SetValue(r.JobType);
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 15).SetValue(r.ProfileNature);
                    if (!string.IsNullOrEmpty(r.HandledFrom)) ws.Cell(currentRow, 16).SetValue(r.HandledFrom);
                }
                else if (r.RowType == "Detail")
                {
                    if (!string.IsNullOrEmpty(r.ServiceHead)) ws.Cell(currentRow, 5).SetValue(r.ServiceHead);
                    ApplyOtherChargeFormula(currentRow, r);
                }
                else if (r.RowType == "Standalone")
                {
                    if (!string.IsNullOrEmpty(r.ProfileOwner)) ws.Cell(currentRow, 1).SetValue(r.ProfileOwner);
                    if (!string.IsNullOrEmpty(r.Stack)) ws.Cell(currentRow, 3).SetValue(r.Stack);
                    if (!string.IsNullOrEmpty(r.ProjectName))   ws.Cell(currentRow, 4).SetValue(r.ProjectName);
                    if (!string.IsNullOrEmpty(r.ServiceHead)) ws.Cell(currentRow, 5).SetValue(r.ServiceHead);
                    ApplyOtherChargeFormula(currentRow, r);
                    if (!string.IsNullOrEmpty(r.StartEndDate))
                    {
                        ws.Cell(currentRow, 12).SetValue(r.StartEndDate);
                        ws.Cell(currentRow, 12).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                    }
                    if (!string.IsNullOrEmpty(r.ProfileNature)) ws.Cell(currentRow, 15).SetValue(r.ProfileNature);
                }
            }

            // ── Per-row styling ─────────────────────────────────────
            int totalCols = withTotalCost ? 17 : 16;
            var rowRange = ws.Range(currentRow, 1, currentRow, totalCols);

            foreach (var cell in rowRange.Cells())
            {
                cell.Style.Font.FontName = "Arial";
                cell.Style.Font.FontSize = 10;
                cell.Style.Font.Bold     = isHeader;
            }

            if (r.IsToBeDiscussed || r.ToBeDiscussed)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("FEE2E2");
            }
            else if (r.IsForeign)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("9BC2E6");
            }
            else if (isHeader)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml(lightBlue);
            }

            currentRow++;
        }

        int lastDataRow = Math.Max(5, currentRow - 1);
        if (withTotalCost)
        {
            ws.Cell(3, 6).FormulaA1 = $"SUM(F5:F{lastDataRow})";
            ws.Cell(3, 9).FormulaA1 = $"SUM(I5:I{lastDataRow})";
            ws.Cell(3, 10).FormulaA1 = $"SUMIF(K5:K{lastDataRow}, 1, J5:J{lastDataRow})";
        }
        else
        {
            ws.Cell(3, 8).FormulaA1 = $"SUM(H5:H{lastDataRow})";
            ws.Cell(3, 9).FormulaA1 = $"SUMIF(J5:J{lastDataRow}, 1, I5:I{lastDataRow})";
        }

        // Recalculate all formulas so workbook opens with pre-cached evaluated values matching backend
        wb.RecalculateAllFormulas();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<List<ProfileInvoiceProcessedRowDto>> GetProcessedInvoicesAsync(string month, int? groupOwnerCode = null, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        var list = new List<ProfileInvoiceProcessedRowDto>();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        string sql = @"
            SELECT 
                pi.cmp_prof_invoice_code,
                pi.prfown_code,
                ISNULL(po.profile_name, 'Unknown (' + CAST(pi.prfown_code AS VARCHAR(20)) + ')') AS profile_name,
                ISNULL(pi.prfgrp_own_code, 0) AS prfgrp_own_code,
                ISNULL(pgo.profile_name, 'None') AS prfgrp_own_name,
                ISNULL(pi.invoice_to, 0) AS invoice_to,
                ISNULL(v.vend_name, 'Unknown (' + CAST(pi.invoice_to AS VARCHAR(20)) + ')') AS invoice_to_name,
                pi.invoice_month,
                ISNULL(pi.total_income_pkr, 0) AS total_income_pkr,
                ISNULL(pi.charged_amt_pkr, 0) AS charged_amt_pkr,
                ISNULL(pi.charged_amt_usd, 0) AS charged_amt_usd,
                pi.ccy,
                pi.status,
                ISNULL(pi.insert_by, '') AS insert_by,
                pi.insert_time,
                pi.project_code,
                ISNULL(p.Proj_name, '') AS project_name,
                ISNULL(st.stack_name, '') AS stack_name,
                ISNULL(p.branch_code, 0) AS branch_code,
                ISNULL(pi.total_usd_cost, 0) AS total_usd_cost
            FROM dbo.Profile_invoicing pi
            LEFT OUTER JOIN prof.Profile_Owners po ON po.PrfOwn_code = pi.prfown_code
            LEFT OUTER JOIN prof.Profile_Owners pgo ON pgo.PrfOwn_code = pi.prfgrp_own_code
            LEFT OUTER JOIN setups.vendors v ON v.vend_code = pi.invoice_to
            LEFT OUTER JOIN mkt.Projects p ON p.project_code = pi.project_code
            LEFT OUTER JOIN setups.Stacks st ON st.stack_code = p.stack_cde
            WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
              AND pi.is_processed = 1";

        if (groupOwnerCode.HasValue && groupOwnerCode.Value > 0)
        {
            sql += " AND (pi.prfgrp_own_code = @grp OR pi.prfown_code = @grp)";
            cmd.Parameters.Add(new SqlParameter("@grp", groupOwnerCode.Value));
        }

        sql += " ORDER BY ISNULL(st.stack_name, 'ZZZ'), ISNULL(p.Proj_name, ''), po.profile_name, pi.cmp_prof_invoice_code";
        cmd.CommandText = sql;
        cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ProfileInvoiceProcessedRowDto
            {
                CmpProfInvoiceCode = Convert.ToInt64(reader.GetValue(0)),
                PrfownCode = Convert.ToInt32(reader.GetValue(1)),
                ProfileName = reader.GetString(2).Trim(),
                PrfgrpOwnCode = Convert.ToInt32(reader.GetValue(3)),
                PrfgrpOwnName = reader.GetString(4).Trim(),
                InvoiceTo = Convert.ToInt32(reader.GetValue(5)),
                InvoiceToName = reader.GetString(6).Trim(),
                InvoiceMonth = reader.GetString(7).Trim(),
                TotalIncomePkr = Convert.ToDecimal(reader.GetValue(8)),
                ChargedAmtPkr = Convert.ToDecimal(reader.GetValue(9)),
                ChargedAmtUsd = Convert.ToDecimal(reader.GetValue(10)),
                Ccy = reader.IsDBNull(11) ? null : Convert.ToInt32(reader.GetValue(11)),
                Status = reader.IsDBNull(12) ? null : reader.GetString(12).Trim(),
                InsertBy = reader.IsDBNull(13) ? null : reader.GetString(13).Trim(),
                InsertTime = reader.IsDBNull(14) ? null : reader.GetDateTime(14),
                ProjectCode = reader.IsDBNull(15) ? null : Convert.ToInt32(reader.GetValue(15)),
                ProjectName = reader.GetString(16).Trim(),
                Stack = reader.GetString(17).Trim(),
                BranchCode = reader.IsDBNull(18) ? 0 : Convert.ToInt32(reader.GetValue(18)),
                IsForeign = !reader.IsDBNull(18) && Convert.ToInt32(reader.GetValue(18)) == ForeignBranchCode,
                TotalCost = Convert.ToDecimal(reader.GetValue(19))
            });
        }

        return list;
    }

    public async Task<List<ProfileInvoiceProcessedProfileDto>> GetProcessedProfilesAsync(
        string month, int? groupOwnerCode = null, bool forceRefresh = false, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        int gCode = groupOwnerCode ?? 0;
        string cacheKey = $"{cleanMonth}_{gCode}";

        if (!forceRefresh && _processedProfilesCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            if ((DateTime.UtcNow - cachedEntry.CachedAt).TotalMinutes < 60)
            {
                return cachedEntry.Data;
            }
        }

        var list = new List<ProfileInvoiceProcessedProfileDto>();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        var ownerCodes = new List<int>();
        using (var cmd = conn.CreateCommand())
        {
            string sql = @"
                SELECT DISTINCT 
                    ISNULL(pi.prfgrp_own_code, pi.prfown_code) AS owner_code
                FROM dbo.Profile_invoicing pi
                WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                  AND pi.is_processed = 1
                  AND ISNULL(pi.prfgrp_own_code, pi.prfown_code) > 0";

            if (groupOwnerCode.HasValue && groupOwnerCode.Value > 0)
            {
                sql += " AND (pi.prfgrp_own_code = @grp OR pi.prfown_code = @grp)";
                cmd.Parameters.Add(Param("@grp", groupOwnerCode.Value));
            }

            sql += " ORDER BY owner_code";
            cmd.CommandText = sql;
            cmd.Parameters.Add(Param("@m", cleanMonth));

            using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                ownerCodes.Add(Convert.ToInt32(rdr.GetValue(0)));
            }
        }

        var invoiceCountsByOwner = new Dictionary<int, (int Count, decimal TotalCost)>();
        using (var cmdSums = conn.CreateCommand())
        {
            cmdSums.CommandText = @"
                SELECT ISNULL(pi.prfgrp_own_code, pi.prfown_code) AS grp_code,
                       COUNT(*),
                       CAST(ISNULL(SUM(ISNULL(pi.total_usd_cost, 0)), 0) AS DECIMAL(18,2))
                FROM dbo.Profile_invoicing pi
                WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                  AND pi.is_processed = 1
                GROUP BY ISNULL(pi.prfgrp_own_code, pi.prfown_code)";
            cmdSums.Parameters.Add(Param("@m", cleanMonth));
            using var sRdr = await cmdSums.ExecuteReaderAsync(ct);
            while (await sRdr.ReadAsync(ct))
            {
                int grp = Convert.ToInt32(sRdr.GetValue(0));
                int count = Convert.ToInt32(sRdr.GetValue(1));
                decimal cost = Convert.ToDecimal(sRdr.GetValue(2));
                invoiceCountsByOwner[grp] = (count, cost);
            }
        }

        var fallbackCodesByOwner = new Dictionary<int, List<long>>();
        using (var cmdCodes = conn.CreateCommand())
        {
            cmdCodes.CommandText = @"
                SELECT ISNULL(pi.prfgrp_own_code, pi.prfown_code) AS grp_code,
                       pi.cmp_prof_invoice_code
                FROM dbo.Profile_invoicing pi
                WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                  AND pi.is_processed = 1";
            cmdCodes.Parameters.Add(Param("@m", cleanMonth));
            using var cRdr = await cmdCodes.ExecuteReaderAsync(ct);
            while (await cRdr.ReadAsync(ct))
            {
                int grp = Convert.ToInt32(cRdr.GetValue(0));
                if (!fallbackCodesByOwner.TryGetValue(grp, out var cList))
                {
                    cList = new List<long>();
                    fallbackCodesByOwner[grp] = cList;
                }
                cList.Add(Convert.ToInt64(cRdr.GetValue(1)));
            }
        }

        // Fetch per-owner emailed status from database
        var emailedStatusByOwner = new Dictionary<int, (bool IsEmailed, DateTime? EmailedAt, string? EmailedTo)>();
        using (var cmdEmailed = conn.CreateCommand())
        {
            cmdEmailed.CommandText = @"
                SELECT ISNULL(pi.prfgrp_own_code, pi.prfown_code) AS grp_code,
                       MAX(CAST(pi.is_emailed AS INT)) AS is_emailed,
                       MAX(pi.emailed_at) AS emailed_at,
                       MAX(pi.emailed_to) AS emailed_to
                FROM dbo.Profile_invoicing pi
                WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                  AND pi.is_processed = 1
                GROUP BY ISNULL(pi.prfgrp_own_code, pi.prfown_code)";
            cmdEmailed.Parameters.Add(Param("@m", cleanMonth));
            using var eRdr = await cmdEmailed.ExecuteReaderAsync(ct);
            while (await eRdr.ReadAsync(ct))
            {
                int grp = Convert.ToInt32(eRdr.GetValue(0));
                bool isEmailed = Convert.ToInt32(eRdr.GetValue(1)) == 1;
                DateTime? emailedAt = eRdr.IsDBNull(2) ? null : eRdr.GetDateTime(2);
                string? emailedTo = eRdr.IsDBNull(3) ? null : eRdr.GetString(3);
                emailedStatusByOwner[grp] = (isEmailed, emailedAt, emailedTo);
            }
        }

        // Fast batch lookup of owner names + saved totals from dbo.profile_total_invoices
        // Eliminates N+1 sequential GetExcelViewAsync calls (40+ owners = 250+ round-trips -> 1 query)
        var ownerNamesMap = new Dictionary<int, string>();
        using (var cmdNames = conn.CreateCommand())
        {
            cmdNames.CommandText = "SELECT PrfOwn_code, profile_name FROM prof.Profile_Owners";
            using var nRdr = await cmdNames.ExecuteReaderAsync(ct);
            while (await nRdr.ReadAsync(ct))
            {
                int id = Convert.ToInt32(nRdr.GetValue(0));
                string name = nRdr.IsDBNull(1) ? $"Owner #{id}" : nRdr.GetString(1).Trim();
                ownerNamesMap[id] = name;
            }
        }

        var savedTotalsMap = new Dictionary<int, (decimal TotalCost, decimal TotalInvoiceAmt)>();
        using (var cmdTotals = conn.CreateCommand())
        {
            cmdTotals.CommandText = @"
                SELECT prfgrp_own_code, ISNULL(total_cost, 0), ISNULL(total_invoice_amt, 0)
                FROM dbo.profile_total_invoices
                WHERE REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m";
            cmdTotals.Parameters.Add(Param("@m", cleanMonth));
            using var tRdr = await cmdTotals.ExecuteReaderAsync(ct);
            while (await tRdr.ReadAsync(ct))
            {
                int grp = Convert.ToInt32(tRdr.GetValue(0));
                decimal cost = Convert.ToDecimal(tRdr.GetValue(1));
                decimal inv = Convert.ToDecimal(tRdr.GetValue(2));
                savedTotalsMap[grp] = (cost, inv);
            }
        }

        foreach (var oCode in ownerCodes)
        {
            int totalInvoiceCount = 0;
            decimal totalUsd = 0;
            if (invoiceCountsByOwner.TryGetValue(oCode, out var counts))
            {
                totalInvoiceCount = counts.Count;
                totalUsd = counts.TotalCost;
            }

            if (savedTotalsMap.TryGetValue(oCode, out var savedTotals))
            {
                var fbCodes = fallbackCodesByOwner.TryGetValue(oCode, out var cList) ? cList : new List<long>();
                string ownerName = ownerNamesMap.TryGetValue(oCode, out var nm) ? nm : $"Owner #{oCode}";

                list.Add(new ProfileInvoiceProcessedProfileDto
                {
                    OwnerCode = oCode,
                    OwnerName = ownerName,
                    Month = cleanMonth,
                    TotalCost = savedTotals.TotalCost,
                    TotalInvoice = savedTotals.TotalInvoiceAmt,
                    TotalActual = savedTotals.TotalInvoiceAmt,
                    TotalOther = 0,
                    RowsCount = totalInvoiceCount > 0 ? totalInvoiceCount : fbCodes.Count,
                    InvoiceCodes = fbCodes,
                    IsEmailed = emailedStatusByOwner.TryGetValue(oCode, out var es) && es.IsEmailed,
                    EmailedAt = emailedStatusByOwner.TryGetValue(oCode, out var es2) ? es2.EmailedAt : null,
                    EmailedTo = emailedStatusByOwner.TryGetValue(oCode, out var es3) ? es3.EmailedTo : null
                });
                continue;
            }

            // Fallback only if owner has no saved record in dbo.profile_total_invoices yet
            var view = await GetExcelViewAsync(oCode, cleanMonth, processedOnly: false, specificOwnerCode: null, ct: ct);

            var invoiceCodes = view.Rows
                .SelectMany(r => (r.ChildInvoiceCodes ?? new List<long>()).Concat(r.CmpProfInvoiceCode.HasValue ? new[] { r.CmpProfInvoiceCode.Value } : Array.Empty<long>()))
                .Where(c => c > 0)
                .Distinct()
                .ToList();

            if (invoiceCodes.Count == 0 && fallbackCodesByOwner.TryGetValue(oCode, out var fbCodes2))
            {
                invoiceCodes = fbCodes2;
            }

            decimal normalizedOtherSum = view.Rows
                .Where(r => r.RowType != "Blank" && r.RowType != "StackHeader" && r.RowType != "ProjectHeader"
                            && r.IsIncluded == true && r.OtherCharge.HasValue && r.OtherCharge.Value > 0)
                .Sum(r => r.OtherCharge!.Value);
            decimal normalizedTotalInvoice = view.ActualChargesSum + normalizedOtherSum;

            list.Add(new ProfileInvoiceProcessedProfileDto
            {
                OwnerCode = oCode,
                OwnerName = string.IsNullOrWhiteSpace(view.GroupOwnerName) ? $"Owner #{oCode}" : view.GroupOwnerName,
                Month = cleanMonth,
                TotalCost = view.TotalCostSum,
                TotalInvoice = normalizedTotalInvoice,
                TotalActual = view.ActualChargesSum,
                TotalOther = normalizedOtherSum,
                RowsCount = totalInvoiceCount > 0 ? totalInvoiceCount : invoiceCodes.Count,
                InvoiceCodes = invoiceCodes,
                IsEmailed = emailedStatusByOwner.TryGetValue(oCode, out var es4) && es4.IsEmailed,
                EmailedAt = emailedStatusByOwner.TryGetValue(oCode, out var es5) ? es5.EmailedAt : null,
                EmailedTo = emailedStatusByOwner.TryGetValue(oCode, out var es6) ? es6.EmailedTo : null
            });
        }

        var sortedList = list.OrderBy(p => p.OwnerName).ToList();
        _processedProfilesCache[cacheKey] = (DateTime.UtcNow, sortedList);
        return sortedList;
    }

    public async Task<(int UnprocessedCount, decimal UnprocessedUsd, string OwnerName)> GetOwnerUnprocessedStatusAsync(
        int ownerCode, string month, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string ownerName = "";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT profile_name FROM prof.Profile_Owners WHERE PrfOwn_code = @own";
            cmd.Parameters.Add(new SqlParameter("@own", ownerCode));
            var nameObj = await cmd.ExecuteScalarAsync(ct);
            ownerName = nameObj?.ToString()?.Trim() ?? $"Owner #{ownerCode}";
        }

        int count = 0;
        decimal usd = 0;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT COUNT(*), ISNULL(SUM(pi.charged_amt_usd), 0)
                FROM dbo.Profile_invoicing pi
                WHERE (pi.prfown_code = @own OR (pi.prfgrp_own_code = @own AND NOT EXISTS (SELECT 1 FROM dbo.Profile_invoicing x WHERE x.prfown_code = @own AND REPLACE(RTRIM(x.invoice_month), '-', '') = @m)))
                  AND REPLACE(RTRIM(pi.invoice_month), '-', '') = @m
                  AND (pi.is_processed = 0 OR pi.is_processed IS NULL)
                  AND (
                      ISNULL(pi.to_be_discussed, 0) = 0
                      OR NOT EXISTS (
                          SELECT 1
                          FROM dbo.Profile_invoicing p_proc
                          WHERE p_proc.prfgrp_own_code = pi.prfgrp_own_code
                            AND REPLACE(RTRIM(p_proc.invoice_month), '-', '') = @m
                            AND p_proc.is_processed = 1
                      )
                  )";
            cmd.Parameters.Add(new SqlParameter("@own", ownerCode));
            cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));

            using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                count = rdr.GetInt32(0);
                usd = rdr.GetDecimal(1);
            }
        }

        // Also check if any rows in source tables haven't been generated in dbo.Profile_invoicing yet
        if (count == 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT COUNT(*), ISNULL(SUM(ci.charged_amt_usd), 0)
                FROM dbo.Company_invoicing ci
                WHERE ci.prfown_code = @own
                  AND REPLACE(RTRIM(ci.invoice_month), '-', '') = @m
                  AND NOT EXISTS (
                      SELECT 1 FROM dbo.Profile_invoicing pi 
                      WHERE pi.prfown_code = ci.prfown_code 
                        AND REPLACE(RTRIM(pi.invoice_month), '-', '') = @m
                  )";
            cmd.Parameters.Add(new SqlParameter("@own", ownerCode));
            cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));
            using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                int ungenCount = rdr.GetInt32(0);
                if (ungenCount > 0)
                {
                    count += ungenCount;
                    usd += rdr.GetDecimal(1);
                }
            }
        }

        return (count, usd, ownerName);
    }

    public async Task<ProfileInvoiceUnprocessedResult> GetUnprocessedInvoicesAsync(string month, bool forceRefresh = false, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        string cacheKey = cleanMonth;
        if (!forceRefresh && _unprocessedInvoicesCache.TryGetValue(cacheKey, out var cachedEntry))
        {
            if ((DateTime.UtcNow - cachedEntry.CachedAt).TotalMinutes < 60)
            {
                return cachedEntry.Data;
            }
        }

        var result = new ProfileInvoiceUnprocessedResult
        {
            MonthYear = cleanMonth
        };

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        // ── Two-part query:
        // Part 1: Owners whose invoices have been GENERATED but still have UNPROCESSED rows
        //         in dbo.Profile_invoicing (is_processed = 0 / NULL).
        //         Opening an invoice (GenerateAndOpenAsync) only inserts rows with is_processed=0,
        //         so these owners must remain visible in the Unprocessed tab until Save Selected is used.
        // Part 2: Owners whose invoices have NOT yet been generated into Profile_invoicing at all
        //         (they still only exist in the source tables: company_invoicing, interviews, recurring).
        cmd.CommandText = @"
            WITH
            -- ── Generated-but-unprocessed owners ──────────────────────────────────
            GeneratedUnprocessed AS (
                SELECT
                    pi.prfgrp_own_code                        AS prfown_code,
                    REPLACE(RTRIM(pi.invoice_month), '-', '') AS invoice_month,
                    COUNT(*)                                   AS pending_rows,
                    CAST(SUM(ISNULL(pi.charged_amt_usd, 0)) AS DECIMAL(18,2)) AS total_pending_usd,
                    CAST(SUM(CASE WHEN ISNULL(pi.total_usd_cost,0) > 0 THEN pi.total_usd_cost
                                  ELSE ISNULL(pi.charged_amt_usd, 0) END) AS DECIMAL(18,2)) AS total_cost
                FROM dbo.Profile_invoicing pi
                WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                  AND (pi.is_processed = 0 OR pi.is_processed IS NULL)
                  AND pi.prfgrp_own_code IS NOT NULL AND pi.prfgrp_own_code > 0
                  AND (
                      ISNULL(pi.to_be_discussed, 0) = 0
                      OR NOT EXISTS (
                          SELECT 1
                          FROM dbo.Profile_invoicing p_proc
                          WHERE p_proc.prfgrp_own_code = pi.prfgrp_own_code
                            AND (REPLACE(RTRIM(p_proc.invoice_month), '-', '') = @m OR RTRIM(p_proc.invoice_month) = @m)
                            AND p_proc.is_processed = 1
                      )
                  )
                GROUP BY pi.prfgrp_own_code, pi.invoice_month
            ),
            -- ── Source-table rows (company + interview + recurring) ────────────────
            SourceAgg AS (
                SELECT 
                    ISNULL(NULLIF(po.ParentProfile_code, 0), ci.prfown_code) AS prfown_code,
                    ci.invoice_month,
                    1 AS company_row, 0 AS interview_row, 0 AS recurring_row,
                    ISNULL(ci.charged_amt_usd, 0) AS pending_usd,
                    CASE WHEN ISNULL(ci.total_usd_cost, 0) > 0 THEN ci.total_usd_cost 
                         ELSE ISNULL(ci.charged_amt_usd, 0) END AS cost_usd
                FROM dbo.company_invoicing ci
                LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = ci.prfown_code
                WHERE (REPLACE(RTRIM(ci.invoice_month), '-', '') = @m OR RTRIM(ci.invoice_month) = @m)
                  AND (ci.charg_type_code IS NULL OR ci.charg_type_code NOT IN (18, 19, 20, 21, 22, 23, 24, 12, 14, 13))
                  AND ci.prfown_code IS NOT NULL AND ci.prfown_code > 0

                UNION ALL

                SELECT 
                    ISNULL(NULLIF(po.ParentProfile_code, 0), pii.prfown_code) AS prfown_code,
                    pii.month_year, 0, 1, 0,
                    CASE WHEN pii.currency_code = 2 THEN ISNULL(pii.paid_amount, 0)
                         WHEN pii.currency_code = 1 AND xr.exch_rate > 0 THEN ROUND(ISNULL(pii.paid_amount, 0) / xr.exch_rate, 0)
                         ELSE ISNULL(pii.paid_amount, 0) END,
                    CASE WHEN pii.currency_code = 2 THEN ISNULL(pii.paid_amount, 0)
                         WHEN pii.currency_code = 1 AND xr.exch_rate > 0 THEN ROUND(ISNULL(pii.paid_amount, 0) / xr.exch_rate, 0)
                         ELSE ISNULL(pii.paid_amount, 0) END
                FROM mkt.profile_int_invoicing pii
                LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = pii.prfown_code
                CROSS JOIN (SELECT TOP 1 ISNULL(rate, 278.0) AS exch_rate FROM setups.exchange_rate ORDER BY ExchangeRateCode_code ASC) xr
                WHERE (REPLACE(RTRIM(pii.month_year), '-', '') = @m OR RTRIM(pii.month_year) = @m)
                  AND pii.prfown_code IS NOT NULL AND pii.prfown_code > 0

                UNION ALL

                SELECT 
                    ISNULL(NULLIF(po.ParentProfile_code, 0), pip.Prfown_code) AS prfown_code,
                    pip.month_year, 0, 0, 1,
                    CASE WHEN pip.currency_code = 2 THEN ISNULL(pip.amount, 0)
                         WHEN pip.currency_code = 1 AND xr.exch_rate > 0 THEN ROUND(ISNULL(pip.amount, 0) / xr.exch_rate, 0)
                         ELSE ISNULL(pip.amount, 0) END,
                    CASE WHEN pip.currency_code = 2 THEN ISNULL(pip.amount, 0)
                         WHEN pip.currency_code = 1 AND xr.exch_rate > 0 THEN ROUND(ISNULL(pip.amount, 0) / xr.exch_rate, 0)
                         ELSE ISNULL(pip.amount, 0) END
                FROM mkt.prof_int_proj_invoicing pip
                LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = pip.Prfown_code
                CROSS JOIN (SELECT TOP 1 ISNULL(rate, 278.0) AS exch_rate FROM setups.exchange_rate ORDER BY ExchangeRateCode_code ASC) xr
                WHERE (REPLACE(RTRIM(pip.month_year), '-', '') = @m OR RTRIM(pip.month_year) = @m)
                  AND pip.Prfown_code IS NOT NULL AND pip.Prfown_code > 0
            ),
            -- ── Not-yet-generated: source owners with NO Profile_invoicing rows ───
            NotGenerated AS (
                SELECT 
                    sa.prfown_code,
                    sa.invoice_month,
                    SUM(sa.company_row)  AS company_rows,
                    SUM(sa.interview_row) AS interview_rows,
                    SUM(sa.recurring_row) AS recurring_rows,
                    COUNT(*) AS pending_rows,
                    CAST(SUM(sa.pending_usd) AS DECIMAL(18,2)) AS total_pending_usd,
                    CAST(SUM(sa.cost_usd)    AS DECIMAL(18,2)) AS total_cost
                FROM SourceAgg sa
                WHERE NOT EXISTS (
                    SELECT 1 FROM dbo.Profile_invoicing pi
                    WHERE (pi.prfown_code = sa.prfown_code OR pi.prfgrp_own_code = sa.prfown_code)
                      AND (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
                )
                GROUP BY sa.prfown_code, sa.invoice_month
            )
            -- ── PART 1: Generated + unprocessed ────────────────────────────────────
            SELECT
                gu.prfown_code,
                ISNULL(po.profile_name, 'Unknown (' + CAST(gu.prfown_code AS VARCHAR(20)) + ')') AS profile_name,
                gu.invoice_month,
                0 AS company_rows, 0 AS interview_rows, 0 AS recurring_rows,
                gu.pending_rows,
                gu.total_pending_usd,
                gu.total_cost
            FROM GeneratedUnprocessed gu
            LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = gu.prfown_code

            UNION ALL

            -- ── PART 2: Not yet generated (Only genuine Profile Group Owners) ──────
            SELECT
                ng.prfown_code,
                ISNULL(po.profile_name, 'Unknown (' + CAST(ng.prfown_code AS VARCHAR(20)) + ')') AS profile_name,
                ng.invoice_month,
                ng.company_rows, ng.interview_rows, ng.recurring_rows,
                ng.pending_rows,
                ng.total_pending_usd,
                ng.total_cost
            FROM NotGenerated ng
            INNER JOIN prof.Profile_Owners po ON po.PrfOwn_code = ng.prfown_code
                 AND (po.is_profgrp_owner = 'Y' OR po.is_profgrp_owner = 'y')
            ORDER BY profile_name, prfown_code";
        cmd.Parameters.Add(new SqlParameter("@m", cleanMonth));
        using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var row = new ProfileInvoiceUnprocessedRowDto
                {
                    PrfownCode = Convert.ToInt32(reader.GetValue(0)),
                    ProfileName = reader.GetString(1).Trim(),
                    InvoiceMonth = reader.GetString(2).Trim(),
                    CompanyRows = Convert.ToInt32(reader.GetValue(3)),
                    InterviewRows = Convert.ToInt32(reader.GetValue(4)),
                    RecurringRows = Convert.ToInt32(reader.GetValue(5)),
                    PendingRows = Convert.ToInt32(reader.GetValue(6)),
                    TotalPendingUsd = Convert.ToDecimal(reader.GetValue(7)),
                    TotalCost = Convert.ToDecimal(reader.GetValue(8))
                };
                result.Rows.Add(row);
            }
        }

        // Exact synchronization matching Processed & Email tab and Excel View:
        // 1. If an owner has saved totals in dbo.profile_total_invoices, use them directly (identical to Processed Tab line 3807-3855).
        // 2. Otherwise fallback to GetExcelViewAsync (identical to Processed Tab line 3858-3885).
        var savedTotalsMap = new Dictionary<int, (decimal TotalCost, decimal TotalInvoiceAmt)>();
        try
        {
            using (var cmdTotals = conn.CreateCommand())
            {
                cmdTotals.CommandText = @"
                    SELECT prfgrp_own_code, ISNULL(total_cost, 0), ISNULL(total_invoice_amt, 0)
                    FROM dbo.profile_total_invoices
                    WHERE REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m";
                cmdTotals.Parameters.Add(Param("@m", cleanMonth));
                using var tRdr = await cmdTotals.ExecuteReaderAsync(ct);
                while (await tRdr.ReadAsync(ct))
                {
                    int grp = Convert.ToInt32(tRdr.GetValue(0));
                    decimal cost = Convert.ToDecimal(tRdr.GetValue(1));
                    decimal inv = Convert.ToDecimal(tRdr.GetValue(2));
                    savedTotalsMap[grp] = (cost, inv);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Profile total invoices lookup warning: {ex.Message}");
        }

        foreach (var row in result.Rows)
        {
            if (savedTotalsMap.TryGetValue(row.PrfownCode, out var saved) && saved.TotalInvoiceAmt > 0)
            {
                row.TotalCost = saved.TotalCost;
                row.TotalPendingUsd = saved.TotalInvoiceAmt;
            }
            else
            {
                try
                {
                    var view = await GetExcelViewAsync(row.PrfownCode, cleanMonth, processedOnly: false, specificOwnerCode: null, ct: ct);
                    decimal normalizedOtherSum = view.Rows
                        .Where(r => r.RowType != "Blank" && r.RowType != "StackHeader" && r.RowType != "ProjectHeader"
                                    && r.IsIncluded == true && r.OtherCharge.HasValue && r.OtherCharge.Value > 0)
                        .Sum(r => r.OtherCharge!.Value);
                    decimal normalizedTotalInvoice = view.ActualChargesSum + normalizedOtherSum;

                    // Always use ExcelView's value — if Excel shows $0, Unprocessed must show $0 too
                    row.TotalPendingUsd = normalizedTotalInvoice;
                    row.TotalCost = view.TotalCostSum;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"GetExcelView fallback warning for owner {row.PrfownCode}: {ex.Message}");
                }
            }
        }

        result.TotalUnprocessedOwners = result.Rows.Count;
        result.TotalPendingRows = result.Rows.Sum(r => r.PendingRows);
        result.TotalPendingUsd = result.Rows.Sum(r => r.TotalPendingUsd);
        result.TotalCostSum = result.Rows.Sum(r => r.TotalCost);

        _unprocessedInvoicesCache[cacheKey] = (DateTime.UtcNow, result);
        return result;
    }

    public async Task<(bool Success, string Message)> UpsertProfileTotalInvoiceAsync(
        ProfileTotalInvoiceUpsertRequest request, string? username, CancellationToken ct = default)
    {
        if (request == null || request.PrfgrpOwnCode <= 0)
            return (false, "Invalid Profile Group Owner code.");

        string cleanMonth = (request.MonthYear ?? "").Trim().Replace("-", "").ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cleanMonth))
            return (false, "Invoice month is required.");

        string user = !string.IsNullOrWhiteSpace(username) ? username.Trim() : "Admin";
        if (user.Length > 20) user = user.Substring(0, 20);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            IF EXISTS (
                SELECT 1 FROM dbo.profile_total_invoices
                WHERE prfgrp_own_code = @grp
                  AND (REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m)
            )
            BEGIN
                UPDATE dbo.profile_total_invoices
                SET total_cost = @cost,
                    total_invoice_amt = @inv,
                    last_modified_by = @user,
                    last_modified_time = GETDATE(),
                    status = ISNULL(@status, status),
                    remarks = ISNULL(@remarks, remarks)
                WHERE prfgrp_own_code = @grp
                  AND (REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m);
            END
            ELSE
            BEGIN
                DECLARE @newCode INT;
                SELECT @newCode = ISNULL(MAX(cmp_prof_total_inv_code), 0) + 1 FROM dbo.profile_total_invoices;

                INSERT INTO dbo.profile_total_invoices
                (
                    cmp_prof_total_inv_code,
                    prfgrp_own_code,
                    invoice_month,
                    invoice_to,
                    status,
                    remarks,
                    insert_by,
                    insert_time,
                    last_modified_by,
                    last_modified_time,
                    posted_dt,
                    ccy,
                    total_cost,
                    total_invoice_amt,
                    exchange_rate
                )
                VALUES
                (
                    @newCode,
                    @grp,
                    @m,
                    1,
                    ISNULL(@status, 'P'),
                    @remarks,
                    @user,
                    GETDATE(),
                    @user,
                    GETDATE(),
                    GETDATE(),
                    2, -- USD
                    @cost,
                    @inv,
                    NULL
                );
            END";

        cmd.Parameters.Add(Param("@grp", request.PrfgrpOwnCode));
        cmd.Parameters.Add(Param("@m", cleanMonth));
        cmd.Parameters.Add(Param("@cost", request.TotalCost));
        cmd.Parameters.Add(Param("@inv", request.TotalInvoiceAmt));
        cmd.Parameters.Add(Param("@user", user));
        cmd.Parameters.Add(Param("@status", (object?)request.Status ?? DBNull.Value));
        cmd.Parameters.Add(Param("@remarks", (object?)request.Remarks ?? DBNull.Value));

        await cmd.ExecuteNonQueryAsync(ct);
        return (true, "Profile total invoice successfully saved.");
    }

    public async Task<List<ProfileTotalInvoiceDto>> GetProfileTotalInvoicesAsync(
        string? month = null, int? prfgrpOwnCode = null, CancellationToken ct = default)
    {
        var list = new List<ProfileTotalInvoiceDto>();
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        string sql = @"
            SELECT 
                pti.cmp_prof_total_inv_code,
                pti.prfgrp_own_code,
                ISNULL(po.profile_name, 'Owner #' + CAST(pti.prfgrp_own_code AS VARCHAR(20))) AS group_owner_name,
                RTRIM(pti.invoice_month) AS invoice_month,
                pti.invoice_to,
                pti.status,
                pti.remarks,
                pti.insert_by,
                pti.insert_time,
                pti.last_modified_by,
                pti.last_modified_time,
                pti.posted_dt,
                pti.ccy,
                ISNULL(pti.total_cost, 0) AS total_cost,
                ISNULL(pti.total_invoice_amt, 0) AS total_invoice_amt,
                pti.exchange_rate
            FROM dbo.profile_total_invoices pti
            LEFT JOIN prof.Profile_Owners po ON po.PrfOwn_code = pti.prfgrp_own_code
            WHERE EXISTS (
                SELECT 1 FROM dbo.Profile_invoicing pi
                WHERE (pi.prfgrp_own_code = pti.prfgrp_own_code OR pi.prfown_code = pti.prfgrp_own_code)
                  AND REPLACE(RTRIM(pi.invoice_month), '-', '') = REPLACE(RTRIM(pti.invoice_month), '-', '')
                  AND pi.is_processed = 1
            )";

        if (!string.IsNullOrWhiteSpace(cleanMonth))
        {
            sql += " AND (REPLACE(RTRIM(pti.invoice_month), '-', '') = @m OR RTRIM(pti.invoice_month) = @m)";
            cmd.Parameters.Add(Param("@m", cleanMonth));
        }
        if (prfgrpOwnCode.HasValue && prfgrpOwnCode.Value > 0)
        {
            sql += " AND pti.prfgrp_own_code = @grp";
            cmd.Parameters.Add(Param("@grp", prfgrpOwnCode.Value));
        }

        sql += " ORDER BY pti.cmp_prof_total_inv_code DESC";
        cmd.CommandText = sql;

        using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            list.Add(new ProfileTotalInvoiceDto
            {
                CmpProfTotalInvCode = rdr.GetInt32(0),
                PrfgrpOwnCode = rdr.GetInt32(1),
                GroupOwnerName = rdr.IsDBNull(2) ? $"Owner #{rdr.GetInt32(1)}" : rdr.GetString(2).Trim(),
                InvoiceMonth = rdr.IsDBNull(3) ? "" : rdr.GetString(3).Trim(),
                InvoiceTo = rdr.IsDBNull(4) ? null : rdr.GetInt32(4),
                Status = rdr.IsDBNull(5) ? null : rdr.GetString(5).Trim(),
                Remarks = rdr.IsDBNull(6) ? null : rdr.GetString(6).Trim(),
                InsertBy = rdr.IsDBNull(7) ? "" : rdr.GetString(7).Trim(),
                InsertTime = rdr.GetDateTime(8),
                LastModifiedBy = rdr.IsDBNull(9) ? null : rdr.GetString(9).Trim(),
                LastModifiedTime = rdr.IsDBNull(10) ? null : rdr.GetDateTime(10),
                PostedDt = rdr.IsDBNull(11) ? null : rdr.GetDateTime(11),
                Ccy = rdr.IsDBNull(12) ? null : rdr.GetInt32(12),
                TotalCost = rdr.IsDBNull(13) ? 0 : Convert.ToDecimal(rdr.GetValue(13)),
                TotalInvoiceAmt = rdr.IsDBNull(14) ? 0 : Convert.ToDecimal(rdr.GetValue(14)),
                ExchangeRate = rdr.IsDBNull(15) ? null : Convert.ToDecimal(rdr.GetValue(15))
            });
        }

        return list;
    }

    public async Task<List<ProfileInvoiceAuditLogDto>> GetAuditLogsAsync(
        string? month = null, int? groupOwnerCode = null, long? cmpProfInvoiceCode = null, CancellationToken ct = default)
    {
        var list = new List<ProfileInvoiceAuditLogDto>();
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        string sql = @"
            SELECT 
                al.id,
                al.username,
                al.timestamp,
                al.invoice_month,
                al.cmp_prof_invoice_code,
                al.project_code,
                al.field_name,
                al.old_value,
                al.new_value,
                al.is_month_finalized,
                ISNULL(p.Proj_name, '') AS project_name,
                ISNULL(st.stack_name, '') AS stack_name,
                ISNULL(p.branch_code, 0) AS branch_code
            FROM dbo.profile_invoice_audit_log al
            LEFT OUTER JOIN mkt.Projects p ON p.project_code = al.project_code
            LEFT OUTER JOIN setups.Stacks st ON st.stack_code = p.stack_cde
            WHERE 1 = 1";

        if (!string.IsNullOrWhiteSpace(month))
        {
            string clean = month.Trim().Replace("-", "").ToUpperInvariant();
            sql += " AND (REPLACE(RTRIM(al.invoice_month), '-', '') = @m OR RTRIM(al.invoice_month) = @m)";
            cmd.Parameters.Add(Param("@m", clean));
        }

        if (cmpProfInvoiceCode.HasValue && cmpProfInvoiceCode.Value > 0)
        {
            sql += " AND al.cmp_prof_invoice_code = @code";
            cmd.Parameters.Add(Param("@code", cmpProfInvoiceCode.Value));
        }

        if (groupOwnerCode.HasValue && groupOwnerCode.Value > 0)
        {
            sql += @" AND (
                al.cmp_prof_invoice_code IN (SELECT cmp_prof_invoice_code FROM dbo.Profile_invoicing WHERE prfgrp_own_code = @grp)
                OR al.project_code IN (SELECT project_code FROM dbo.Profile_invoicing WHERE prfgrp_own_code = @grp)
            )";
            cmd.Parameters.Add(Param("@grp", groupOwnerCode.Value));
        }

        sql += " ORDER BY al.timestamp DESC, al.id DESC";
        cmd.CommandText = sql;

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ProfileInvoiceAuditLogDto
            {
                Id = reader.GetInt32(0),
                Username = reader.GetString(1).Trim(),
                Timestamp = reader.GetDateTime(2),
                InvoiceMonth = reader.GetString(3).Trim(),
                CmpProfInvoiceCode = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                ProjectCode = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                FieldName = reader.GetString(6).Trim(),
                OldValue = reader.IsDBNull(7) ? null : reader.GetString(7),
                NewValue = reader.IsDBNull(8) ? null : reader.GetString(8),
                IsMonthFinalized = reader.GetBoolean(9),
                ProjectName = reader.GetString(10).Trim(),
                Stack = reader.GetString(11).Trim(),
                BranchCode = reader.IsDBNull(12) ? 0 : Convert.ToInt32(reader.GetValue(12)),
                IsForeign = !reader.IsDBNull(12) && Convert.ToInt32(reader.GetValue(12)) == ForeignBranchCode
            });
        }

        return list;
    }

    public async Task<List<ProfileInvoiceDiscussedRowDto>> GetDiscussedInvoicesAsync(
        string month, int? groupOwnerCode = null, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        var list = new List<ProfileInvoiceDiscussedRowDto>();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        string sql = @"
            SELECT 
                pi.cmp_prof_invoice_code,
                pi.prfown_code,
                ISNULL(po.profile_name, 'Unknown') AS profile_name,
                ISNULL(pi.prfgrp_own_code, 0) AS prfgrp_own_code,
                ISNULL(pgo.profile_name, 'None') AS prfgrp_own_name,
                pi.project_code,
                ISNULL(p.Proj_name, '') AS project_name,
                ISNULL(pi.remarks, '') AS remarks,
                pi.invoice_month,
                ISNULL(pi.charged_amt_usd, 0) AS charged_amt_usd,
                ISNULL(pi.total_usd_cost, 0) AS total_usd_cost,
                ISNULL(pi.status, 'P') AS status,
                ISNULL(pi.is_included, 1) AS is_included,
                ISNULL(pi.invoice_number, '') AS invoice_number,
                ISNULL(pi.to_be_discussed, 0) AS to_be_discussed,
                pi.discuss_note,
                pi.discuss_marked_by,
                pi.discuss_marked_time,
                ISNULL(pi.last_modified_by, ISNULL(pi.insert_by, '')) AS last_modified_by,
                ISNULL(pi.last_modified_time, pi.insert_time) AS last_modified_time,
                ISNULL(st.stack_name, '') AS stack_name,
                ISNULL(p.branch_code, 0) AS branch_code
            FROM dbo.Profile_invoicing pi
            LEFT OUTER JOIN prof.Profile_Owners po ON po.PrfOwn_code = pi.prfown_code
            LEFT OUTER JOIN prof.Profile_Owners pgo ON pgo.PrfOwn_code = pi.prfgrp_own_code
            LEFT OUTER JOIN mkt.Projects p ON p.project_code = pi.project_code
            LEFT OUTER JOIN setups.Stacks st ON st.stack_code = p.stack_cde
            WHERE (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)
              AND ISNULL(pi.to_be_discussed, 0) = 1";

        if (groupOwnerCode.HasValue && groupOwnerCode.Value > 0)
        {
            sql += " AND pi.prfgrp_own_code = @grp";
            cmd.Parameters.Add(Param("@grp", groupOwnerCode.Value));
        }

        sql += " ORDER BY ISNULL(st.stack_name, 'ZZZ'), ISNULL(p.Proj_name, ''), po.profile_name, pi.cmp_prof_invoice_code";
        cmd.CommandText = sql;
        cmd.Parameters.Add(Param("@m", cleanMonth));

        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ProfileInvoiceDiscussedRowDto
            {
                CmpProfInvoiceCode = Convert.ToInt64(reader.GetValue(0)),
                PrfownCode = Convert.ToInt32(reader.GetValue(1)),
                ProfileName = reader.GetString(2).Trim(),
                PrfgrpOwnCode = Convert.ToInt32(reader.GetValue(3)),
                PrfgrpOwnName = reader.GetString(4).Trim(),
                ProjectCode = reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5)),
                ProjectName = reader.GetString(6).Trim(),
                ServiceHead = reader.GetString(7).Trim(),
                InvoiceMonth = reader.GetString(8).Trim(),
                ChargedAmtUsd = Convert.ToDecimal(reader.GetValue(9)),
                TotalCost = Convert.ToDecimal(reader.GetValue(10)),
                Status = reader.GetString(11).Trim(),
                IsIncluded = Convert.ToBoolean(reader.GetValue(12)),
                InvoiceNumber = reader.IsDBNull(13) ? "" : reader.GetString(13).Trim(),
                ToBeDiscussed = Convert.ToBoolean(reader.GetValue(14)),
                DiscussNote = reader.IsDBNull(15) ? null : reader.GetString(15).Trim(),
                DiscussMarkedBy = reader.IsDBNull(16) ? null : reader.GetString(16).Trim(),
                DiscussMarkedTime = reader.IsDBNull(17) ? null : reader.GetDateTime(17),
                LastModifiedBy = reader.IsDBNull(18) ? "" : reader.GetString(18).Trim(),
                LastModifiedTime = reader.IsDBNull(19) ? null : reader.GetDateTime(19),
                Stack = reader.GetString(20).Trim(),
                BranchCode = reader.IsDBNull(21) ? 0 : Convert.ToInt32(reader.GetValue(21)),
                IsForeign = !reader.IsDBNull(21) && Convert.ToInt32(reader.GetValue(21)) == ForeignBranchCode
            });
        }

        return list;
    }

    public async Task<(bool Success, string Message, int UpdatedCount)> AddToBeDiscussedAsync(
        List<long> codes, string? note, string username, CancellationToken ct = default)
    {
        if (codes == null || codes.Count == 0)
            return (false, "No invoice codes provided.", 0);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username);
        string? cleanNote = string.IsNullOrWhiteSpace(note) ? null : (note.Trim().Length > 500 ? note.Trim().Substring(0, 500) : note.Trim());

        int updatedCount = 0;
        foreach (var code in codes.Distinct())
        {
            // 1. Fetch current row state
            bool exists = false;
            string invoiceMonth = "";
            bool currToBeDiscussed = false;
            string? currNote = null;

            using (var cmdFetch = conn.CreateCommand())
            {
                cmdFetch.CommandText = @"
                    SELECT invoice_month, ISNULL(to_be_discussed, 0), discuss_note 
                    FROM dbo.Profile_invoicing 
                    WHERE cmp_prof_invoice_code = @code";
                cmdFetch.Parameters.Add(Param("@code", code));
                using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    exists = true;
                    invoiceMonth = rdr.GetString(0).Trim();
                    currToBeDiscussed = rdr.GetBoolean(1);
                    currNote = rdr.IsDBNull(2) ? null : rdr.GetString(2).Trim();
                }
            }

            if (!exists) continue;

            bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

            // 2. Only update & audit if value changed or note updated
            if (!currToBeDiscussed)
            {
                using (var cmdUpd = conn.CreateCommand())
                {
                    cmdUpd.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET to_be_discussed = 1,
                            discuss_note = @note,
                            discuss_marked_by = @user,
                            discuss_marked_time = SYSUTCDATETIME(),
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @code";
                    cmdUpd.Parameters.Add(ParamOrNull("@note", cleanNote, 500));
                    cmdUpd.Parameters.Add(Param("@user", userLog));
                    cmdUpd.Parameters.Add(Param("@code", code));
                    await cmdUpd.ExecuteNonQueryAsync(ct);
                }

                // Audit log for to_be_discussed flag change
                using (var cmdAudit = conn.CreateCommand())
                {
                    cmdAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @code, 'to_be_discussed', '0', '1', @isFinalized)";
                    cmdAudit.Parameters.Add(Param("@user", userLog));
                    cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
                    cmdAudit.Parameters.Add(Param("@code", code));
                    cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdAudit.ExecuteNonQueryAsync(ct);
                }

                if (!string.IsNullOrWhiteSpace(cleanNote))
                {
                    using var cmdNoteAudit = conn.CreateCommand();
                    cmdNoteAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @code, 'discuss_note', NULL, @newNote, @isFinalized)";
                    cmdNoteAudit.Parameters.Add(Param("@user", userLog));
                    cmdNoteAudit.Parameters.Add(Param("@m", invoiceMonth));
                    cmdNoteAudit.Parameters.Add(Param("@code", code));
                    cmdNoteAudit.Parameters.Add(Param("@newNote", cleanNote));
                    cmdNoteAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdNoteAudit.ExecuteNonQueryAsync(ct);
                }

                updatedCount++;
            }
            else if (cleanNote != null && cleanNote != currNote)
            {
                // Already in To Be Discussed, but note updated
                using (var cmdUpd = conn.CreateCommand())
                {
                    cmdUpd.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET discuss_note = @note,
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @code";
                    cmdUpd.Parameters.Add(ParamOrNull("@note", cleanNote, 500));
                    cmdUpd.Parameters.Add(Param("@user", userLog));
                    cmdUpd.Parameters.Add(Param("@code", code));
                    await cmdUpd.ExecuteNonQueryAsync(ct);
                }

                using var cmdNoteAudit = conn.CreateCommand();
                cmdNoteAudit.CommandText = @"
                    INSERT INTO dbo.profile_invoice_audit_log 
                        (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                    VALUES 
                        (@user, SYSUTCDATETIME(), @m, @code, 'discuss_note', @oldNote, @newNote, @isFinalized)";
                cmdNoteAudit.Parameters.Add(Param("@user", userLog));
                cmdNoteAudit.Parameters.Add(Param("@m", invoiceMonth));
                cmdNoteAudit.Parameters.Add(Param("@code", code));
                cmdNoteAudit.Parameters.Add(ParamOrNull("@oldNote", currNote));
                cmdNoteAudit.Parameters.Add(Param("@newNote", cleanNote));
                cmdNoteAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                await cmdNoteAudit.ExecuteNonQueryAsync(ct);
            }
        }

        if (updatedCount > 0) InvalidateProcessedProfilesCache();
        return (true, $"Marked {updatedCount} invoice(s) for discussion.", updatedCount);
    }

    public async Task<(bool Success, string Message, int UpdatedCount)> RemoveFromToBeDiscussedAsync(
        List<long> codes, string username, CancellationToken ct = default)
    {
        if (codes == null || codes.Count == 0)
            return (false, "No invoice codes provided.", 0);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username);

        int updatedCount = 0;
        foreach (var code in codes.Distinct())
        {
            bool exists = false;
            string invoiceMonth = "";
            bool currToBeDiscussed = false;

            using (var cmdFetch = conn.CreateCommand())
            {
                cmdFetch.CommandText = @"
                    SELECT invoice_month, ISNULL(to_be_discussed, 0)
                    FROM dbo.Profile_invoicing 
                    WHERE cmp_prof_invoice_code = @code";
                cmdFetch.Parameters.Add(Param("@code", code));
                using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    exists = true;
                    invoiceMonth = rdr.GetString(0).Trim();
                    currToBeDiscussed = rdr.GetBoolean(1);
                }
            }

            if (!exists || !currToBeDiscussed) continue;

            bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

            using (var cmdUpd = conn.CreateCommand())
            {
                cmdUpd.CommandText = @"
                    UPDATE dbo.Profile_invoicing
                    SET to_be_discussed = 0,
                        last_modified_by = @user,
                        last_modified_time = GETDATE()
                    WHERE cmp_prof_invoice_code = @code";
                cmdUpd.Parameters.Add(Param("@user", userLog));
                cmdUpd.Parameters.Add(Param("@code", code));
                await cmdUpd.ExecuteNonQueryAsync(ct);
            }

            // Audit log for to_be_discussed removal
            using (var cmdAudit = conn.CreateCommand())
            {
                cmdAudit.CommandText = @"
                    INSERT INTO dbo.profile_invoice_audit_log 
                        (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                    VALUES 
                        (@user, SYSUTCDATETIME(), @m, @code, 'to_be_discussed', '1', '0', @isFinalized)";
                cmdAudit.Parameters.Add(Param("@user", userLog));
                cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
                cmdAudit.Parameters.Add(Param("@code", code));
                cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                await cmdAudit.ExecuteNonQueryAsync(ct);
            }

            updatedCount++;
        }

        if (updatedCount > 0) InvalidateProcessedProfilesCache();
        return (true, $"Removed {updatedCount} invoice(s) from To Be Discussed.", updatedCount);
    }

    public async Task<(bool Success, string Message)> UpdateDiscussNoteAsync(
        long code, string? note, string username, CancellationToken ct = default)
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username);
        string? cleanNote = string.IsNullOrWhiteSpace(note) ? null : (note.Trim().Length > 500 ? note.Trim().Substring(0, 500) : note.Trim());

        string invoiceMonth = "";
        string? currNote = null;
        using (var cmdFetch = conn.CreateCommand())
        {
            cmdFetch.CommandText = "SELECT invoice_month, discuss_note FROM dbo.Profile_invoicing WHERE cmp_prof_invoice_code = @code";
            cmdFetch.Parameters.Add(Param("@code", code));
            using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                invoiceMonth = rdr.GetString(0).Trim();
                currNote = rdr.IsDBNull(1) ? null : rdr.GetString(1).Trim();
            }
            else
            {
                return (false, $"Invoice #{code} not found.");
            }
        }

        if (cleanNote == currNote)
            return (true, "No change in note.");

        bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

        using (var cmdUpd = conn.CreateCommand())
        {
            cmdUpd.CommandText = @"
                UPDATE dbo.Profile_invoicing 
                SET discuss_note = @note,
                    last_modified_by = @user,
                    last_modified_time = GETDATE()
                WHERE cmp_prof_invoice_code = @code";
            cmdUpd.Parameters.Add(ParamOrNull("@note", cleanNote, 500));
            cmdUpd.Parameters.Add(Param("@user", userLog));
            cmdUpd.Parameters.Add(Param("@code", code));
            await cmdUpd.ExecuteNonQueryAsync(ct);
        }

        using (var cmdAudit = conn.CreateCommand())
        {
            cmdAudit.CommandText = @"
                INSERT INTO dbo.profile_invoice_audit_log 
                    (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                VALUES 
                    (@user, SYSUTCDATETIME(), @m, @code, 'discuss_note', @oldNote, @newNote, @isFinalized)";
            cmdAudit.Parameters.Add(Param("@user", userLog));
            cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
            cmdAudit.Parameters.Add(Param("@code", code));
            cmdAudit.Parameters.Add(ParamOrNull("@oldNote", currNote));
            cmdAudit.Parameters.Add(ParamOrNull("@newNote", cleanNote));
            cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
            await cmdAudit.ExecuteNonQueryAsync(ct);
        }

        return (true, "Discuss note updated.");
    }

    public async Task<(bool Success, string Message, int UpdatedCount)> ProcessInvoicesAsync(
        List<long> codes, string username, CancellationToken ct = default)
    {
        if (codes == null || codes.Count == 0)
            return (false, "No invoice codes provided.", 0);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username);
        int updatedCount = 0;

        foreach (var code in codes.Distinct())
        {
            bool exists = false;
            string invoiceMonth = "";
            bool currIsProcessed = false;
            string currStatus = "";

            using (var cmdFetch = conn.CreateCommand())
            {
                cmdFetch.CommandText = @"
                    SELECT invoice_month, ISNULL(is_processed, 0), ISNULL(status, '')
                    FROM dbo.Profile_invoicing 
                    WHERE cmp_prof_invoice_code = @code";
                cmdFetch.Parameters.Add(Param("@code", code));
                using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    exists = true;
                    invoiceMonth = rdr.GetString(0).Trim();
                    currIsProcessed = rdr.GetBoolean(1);
                    currStatus = rdr.GetString(2).Trim();
                }
            }

            if (!exists) continue;

            bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

            if (!currIsProcessed || currStatus != "P")
            {
                using (var cmdUpd = conn.CreateCommand())
                {
                    cmdUpd.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET is_processed = 1,
                            status = 'P',
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @code";
                    cmdUpd.Parameters.Add(Param("@user", userLog));
                    cmdUpd.Parameters.Add(Param("@code", code));
                    await cmdUpd.ExecuteNonQueryAsync(ct);
                }

                // Audit log for is_processed change
                using (var cmdAudit = conn.CreateCommand())
                {
                    cmdAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @code, 'is_processed', @oldVal, '1', @isFinalized)";
                    cmdAudit.Parameters.Add(Param("@user", userLog));
                    cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
                    cmdAudit.Parameters.Add(Param("@code", code));
                    cmdAudit.Parameters.Add(Param("@oldVal", currIsProcessed ? "1" : "0"));
                    cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdAudit.ExecuteNonQueryAsync(ct);
                }

                updatedCount++;
            }
        }

        // ── Auto-populate applied_charges and actual_charges for any project in these processed rows that doesn't have them yet ──
        if (codes.Count > 0)
        {
            try
            {
                using var cmdSync = conn.CreateCommand();
                cmdSync.CommandText = @"
                    ;WITH DistinctProjects AS (
                        SELECT DISTINCT project_code, invoice_month, prfgrp_own_code
                        FROM dbo.Profile_invoicing
                        WHERE cmp_prof_invoice_code IN (" + string.Join(",", codes.Distinct()) + @")
                          AND project_code IS NOT NULL AND project_code > 0
                    )
                    SELECT dp.project_code, dp.invoice_month, dp.prfgrp_own_code, ISNULL(p.proj_rate, 0),
                           (SELECT TOP 1 pin.pro_rate_days FROM mkt.project_invoicing pin WHERE pin.project_code = dp.project_code AND REPLACE(RTRIM(pin.month_year), '-', '') = REPLACE(RTRIM(dp.invoice_month), '-', '') AND pin.resource_type IN ('JH', 'SL')),
                           (SELECT TOP 1 pin.month_days FROM mkt.project_invoicing pin WHERE pin.project_code = dp.project_code AND REPLACE(RTRIM(pin.month_year), '-', '') = REPLACE(RTRIM(dp.invoice_month), '-', '') AND pin.resource_type IN ('JH', 'SL')),
                           (SELECT TOP 1 pi.cmp_prof_invoice_code FROM dbo.Profile_invoicing pi WHERE pi.project_code = dp.project_code AND REPLACE(RTRIM(pi.invoice_month), '-', '') = REPLACE(RTRIM(dp.invoice_month), '-', '') AND pi.prfgrp_own_code = dp.prfgrp_own_code ORDER BY CASE WHEN pi.resource_type = 'JH' THEN 1 WHEN pi.resource_type = 'SL' THEN 2 ELSE 3 END, pi.cmp_prof_invoice_code ASC) AS target_code,
                           (SELECT MAX(pi.applied_charges) FROM dbo.Profile_invoicing pi WHERE pi.project_code = dp.project_code AND REPLACE(RTRIM(pi.invoice_month), '-', '') = REPLACE(RTRIM(dp.invoice_month), '-', '') AND pi.prfgrp_own_code = dp.prfgrp_own_code) AS cur_applied,
                           (SELECT MAX(pi.actual_charges) FROM dbo.Profile_invoicing pi WHERE pi.project_code = dp.project_code AND REPLACE(RTRIM(pi.invoice_month), '-', '') = REPLACE(RTRIM(dp.invoice_month), '-', '') AND pi.prfgrp_own_code = dp.prfgrp_own_code) AS cur_actual
                    FROM DistinctProjects dp
                    JOIN mkt.Projects p ON p.project_code = dp.project_code";

                var updatesToApply = new List<(long TargetCode, int Applied, int Actual, int ProjCode, string Month, int Grp)>();
                using (var rdr = await cmdSync.ExecuteReaderAsync(ct))
                {
                    while (await rdr.ReadAsync(ct))
                    {
                        int prjCode = rdr.GetInt32(0);
                        string invM = rdr.GetString(1);
                        int grpCode = rdr.GetInt32(2);
                        decimal pRate = Convert.ToDecimal(rdr.GetValue(3));
                        int? pDays = rdr.IsDBNull(4) ? null : rdr.GetInt32(4);
                        int? mDays = rdr.IsDBNull(5) ? null : rdr.GetInt32(5);
                        long? tCode = rdr.IsDBNull(6) ? null : Convert.ToInt64(rdr.GetValue(6));
                        int? curApp = rdr.IsDBNull(7) ? null : rdr.GetInt32(7);
                        int? curAct = rdr.IsDBNull(8) ? null : rdr.GetInt32(8);

                        if (!tCode.HasValue || tCode.Value <= 0) continue;

                        int appliedVal = curApp ?? (int)Math.Round(pRate);
                        int actualVal = curAct ?? (
                            (pDays.HasValue && mDays.HasValue && mDays.Value > 0)
                                ? (int)Math.Round((float)pRate / mDays.Value * pDays.Value)
                                : appliedVal
                        );

                        if (curApp == null || curAct == null)
                        {
                            updatesToApply.Add((tCode.Value, appliedVal, actualVal, prjCode, invM, grpCode));
                        }
                    }
                }

                foreach (var upd in updatesToApply)
                {
                    using var cmdApply = conn.CreateCommand();
                    cmdApply.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET applied_charges = @app,
                            actual_charges = @act,
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @tCode;

                        UPDATE dbo.Profile_invoicing
                        SET applied_charges = NULL,
                            actual_charges = NULL
                        WHERE project_code = @p
                          AND REPLACE(RTRIM(invoice_month), '-', '') = REPLACE(RTRIM(@m), '-', '')
                          AND prfgrp_own_code = @grp
                          AND cmp_prof_invoice_code <> @tCode;";

                    cmdApply.Parameters.Add(Param("@app", upd.Applied));
                    cmdApply.Parameters.Add(Param("@act", upd.Actual));
                    cmdApply.Parameters.Add(Param("@user", userLog));
                    cmdApply.Parameters.Add(Param("@tCode", upd.TargetCode));
                    cmdApply.Parameters.Add(Param("@p", upd.ProjCode));
                    cmdApply.Parameters.Add(Param("@m", upd.Month));
                    cmdApply.Parameters.Add(Param("@grp", upd.Grp));
                    await cmdApply.ExecuteNonQueryAsync(ct);
                }
            }
            catch { /* non-fatal, background charge sync */ }
        }

        InvalidateProcessedProfilesCache();
        return (true, $"{updatedCount} invoice(s) processed successfully.", updatedCount);
    }

    public async Task<(bool Success, string Message, int UpdatedCount)> ProcessInvoicesByOwnerAsync(
        List<int> prfownCodes, string month, string username, CancellationToken ct = default)
    {
        if (prfownCodes == null || prfownCodes.Count == 0)
            return (false, "No owner codes provided.", 0);
        if (string.IsNullOrWhiteSpace(month))
            return (false, "Month is required.", 0);

        string cleanMonth = month.Trim().Replace("-", "").ToUpperInvariant();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        // Build IN clause safely using parameter per code
        var paramNames = prfownCodes.Select((_, i) => $"@own{i}").ToList();
        string inClause = string.Join(",", paramNames);

        var codes = new List<long>();
        using (var cmdFetch = conn.CreateCommand())
        {
            cmdFetch.CommandText = $@"
                SELECT cmp_prof_invoice_code
                FROM dbo.Profile_invoicing
                WHERE (prfown_code IN ({inClause}) OR prfgrp_own_code IN ({inClause}))
                  AND (REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m)
                  AND ISNULL(is_processed, 0) = 0";
            cmdFetch.Parameters.Add(Param("@m", cleanMonth));
            for (int i = 0; i < prfownCodes.Count; i++)
                cmdFetch.Parameters.Add(Param(paramNames[i], prfownCodes[i]));

            using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
                codes.Add(rdr.GetInt64(0));
        }

        if (codes.Count == 0)
            return (true, "No unprocessed invoices found for the selected owners.", 0);

        return await ProcessInvoicesAsync(codes, username, ct);
    }

    public async Task<(bool Success, string Message, int UpdatedCount)> UnprocessInvoicesAsync(
        List<long> codes, string username, CancellationToken ct = default)
    {
        if (codes == null || codes.Count == 0)
            return (false, "No invoice codes provided.", 0);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System" : (username.Length > 20 ? username.Substring(0, 20) : username);
        int updatedCount = 0;

        foreach (var code in codes.Distinct())
        {
            bool exists = false;
            string invoiceMonth = "";
            bool currIsProcessed = false;

            using (var cmdFetch = conn.CreateCommand())
            {
                cmdFetch.CommandText = @"
                    SELECT invoice_month, ISNULL(is_processed, 0)
                    FROM dbo.Profile_invoicing 
                    WHERE cmp_prof_invoice_code = @code";
                cmdFetch.Parameters.Add(Param("@code", code));
                using var rdr = await cmdFetch.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    exists = true;
                    invoiceMonth = rdr.GetString(0).Trim();
                    currIsProcessed = rdr.GetBoolean(1);
                }
            }

            if (!exists) continue;

            bool isFinalized = await IsMonthFinalizedAsync(invoiceMonth, ct);

            if (currIsProcessed)
            {
                using (var cmdUpd = conn.CreateCommand())
                {
                    cmdUpd.CommandText = @"
                        UPDATE dbo.Profile_invoicing
                        SET is_processed = 0,
                            last_modified_by = @user,
                            last_modified_time = GETDATE()
                        WHERE cmp_prof_invoice_code = @code";
                    cmdUpd.Parameters.Add(Param("@user", userLog));
                    cmdUpd.Parameters.Add(Param("@code", code));
                    await cmdUpd.ExecuteNonQueryAsync(ct);
                }

                using (var cmdAudit = conn.CreateCommand())
                {
                    cmdAudit.CommandText = @"
                        INSERT INTO dbo.profile_invoice_audit_log 
                            (username, timestamp, invoice_month, cmp_prof_invoice_code, field_name, old_value, new_value, is_month_finalized)
                        VALUES 
                            (@user, SYSUTCDATETIME(), @m, @code, 'is_processed', '1', '0', @isFinalized)";
                    cmdAudit.Parameters.Add(Param("@user", userLog));
                    cmdAudit.Parameters.Add(Param("@m", invoiceMonth));
                    cmdAudit.Parameters.Add(Param("@code", code));
                    cmdAudit.Parameters.Add(Param("@isFinalized", isFinalized));
                    await cmdAudit.ExecuteNonQueryAsync(ct);
                }

                updatedCount++;
            }
        }

        InvalidateProcessedProfilesCache();
        return (true, $"{updatedCount} invoice(s) moved back to active.", updatedCount);
    }

    public async Task<List<string>> GetInvoicedMonthsAsync(int? groupOwnerCode = null, CancellationToken ct = default)
    {
        var months = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Standard invoicing months for current year up to previous completed month:
        // In November (month 11) 2026: now.Month - 1 = 10 (OCT) -> JAN26 to OCT26.
        // In December (month 12) 2026: now.Month - 1 = 11 (NOV) -> JAN26 to NOV26.
        // In January (month 1) 2027: now.Month - 1 = 0 -> include all 12 months of previous year (JAN26 to DEC26).
        var now = DateTime.Now;
        int currentYear = now.Year;
        string yearSuffix = (currentYear % 100).ToString("D2");
        string[] monthNames = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];

        int maxMonth = now.Month - 1;
        if (maxMonth < 1)
        {
            string prevYearSuffix = ((currentYear - 1) % 100).ToString("D2");
            for (int m = 1; m <= 12; m++)
            {
                months.Add($"{monthNames[m - 1]}{prevYearSuffix}");
            }
        }
        else
        {
            if (maxMonth > 12) maxMonth = 12;
            for (int m = 1; m <= maxMonth; m++)
            {
                months.Add($"{monthNames[m - 1]}{yearSuffix}");
            }
        }

        // 2. Also include any distinct months present in dbo.Profile_invoicing
        try
        {
            var conn = _db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(ct);
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT DISTINCT REPLACE(RTRIM(invoice_month), '-', '') AS m
                FROM dbo.Profile_invoicing
                WHERE invoice_month IS NOT NULL AND LTRIM(RTRIM(invoice_month)) <> ''";

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(0))
                {
                    string raw = reader.GetString(0).Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(raw))
                    {
                        months.Add(raw);
                    }
                }
            }
        }
        catch
        {
            // If DB query fails, fallback to generated months
        }

        // Return sorted chronologically: JAN26, FEB26, ... OCT26
        return months.OrderBy(m => ParseMonthYearSortKey(m)).ToList();
    }

    private static int ParseMonthYearSortKey(string monthYear)
    {
        if (string.IsNullOrWhiteSpace(monthYear)) return 0;
        string clean = monthYear.Trim().Replace("-", "").ToUpperInvariant();
        if (clean.Length < 5) return 0;

        string mPart = clean.Substring(0, 3);
        string yPart = clean.Substring(3);

        int monthNum = mPart switch
        {
            "JAN" => 1,
            "FEB" => 2,
            "MAR" => 3,
            "APR" => 4,
            "MAY" => 5,
            "JUN" => 6,
            "JUL" => 7,
            "AUG" => 8,
            "SEP" => 9,
            "OCT" => 10,
            "NOV" => 11,
            "DEC" => 12,
            _ => 0
        };

        if (int.TryParse(yPart, out int yr))
        {
            int fullYear = yr < 100 ? (2000 + yr) : yr;
            return fullYear * 100 + monthNum;
        }

        return monthNum;
    }

    /// <summary>
    /// Generate (save) invoices for the given prfown_code + month if not already generated,
    /// then return the Excel view. Safe to call repeatedly — skips generation if rows exist.
    /// </summary>
    public async Task<ProfileInvoiceGenerateOpenResult> GenerateAndOpenAsync(
        int prfownCode, string month, string username, CancellationToken ct = default)
    {
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        var result = new ProfileInvoiceGenerateOpenResult();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        // 1. Resolve the group owner code for this individual prfown_code.
        //    If the owner has no parent (ParentProfile_code IS NULL or = 0), it IS the group owner.
        //    Otherwise walk up one level to its parent.
        int groupOwnerCode = prfownCode;
        string groupOwnerName = "";

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT po.PrfOwn_code, po.profile_name,
                       ISNULL(po.ParentProfile_code, 0) AS parent_code,
                       ISNULL(parent.PrfOwn_code, 0)   AS resolved_grp,
                       ISNULL(parent.profile_name, '')  AS resolved_grp_name
                FROM prof.Profile_Owners po
                LEFT JOIN prof.Profile_Owners parent ON parent.PrfOwn_code = po.ParentProfile_code
                WHERE po.PrfOwn_code = @p";
            cmd.Parameters.Add(Param("@p", prfownCode));

            using var rdr = await cmd.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                int parentCode = rdr.IsDBNull(2) ? 0 : rdr.GetInt32(2);
                if (parentCode > 0 && parentCode != prfownCode)
                {
                    // This is a child — use parent as group owner
                    groupOwnerCode = rdr.IsDBNull(3) ? prfownCode : rdr.GetInt32(3);
                    groupOwnerName = rdr.IsDBNull(4) ? "" : rdr.GetString(4).Trim();
                }
                else
                {
                    // This IS a group owner (or standalone owner with no parent)
                    groupOwnerCode = prfownCode;
                    groupOwnerName = rdr.IsDBNull(1) ? $"Owner #{prfownCode}" : rdr.GetString(1).Trim();
                }
            }
            else
            {
                result.Success = false;
                result.Message = $"Profile owner {prfownCode} not found.";
                return result;
            }
        }

        result.GroupOwnerCode = groupOwnerCode;
        result.GroupOwnerName = groupOwnerName;

        // 2. Check if Profile_invoicing rows already exist for this group owner + month
        bool alreadyExists = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT COUNT(*)
                FROM dbo.Profile_invoicing
                WHERE (prfgrp_own_code = @grp OR prfown_code = @grp)
                  AND REPLACE(RTRIM(invoice_month), '-', '') = @m";
            cmd.Parameters.Add(Param("@grp", groupOwnerCode));
            cmd.Parameters.Add(Param("@m", cleanMonth));
            var cnt = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
            alreadyExists = cnt > 0;
        }

        result.AlreadyExisted = alreadyExists;

        if (!alreadyExists)
        {
            // 3. Generate (save) invoices — calls CalculateDryRunAsync_Internal + inserts rows
            var saveReq = new ProfileInvoiceSaveRequest
            {
                GroupOwnerCode = groupOwnerCode,
                MonthYear      = cleanMonth,
                InsertedBy     = string.IsNullOrWhiteSpace(username) ? "System" : username
            };

            var saveRes = await SaveAsync(saveReq, ct);

            if (!saveRes.Success)
            {
                // If another concurrent request beat us (409-style), that's fine — rows now exist
                if (saveRes.ErrorMessage?.Contains("already exist") == true)
                {
                    alreadyExists = true;
                    result.AlreadyExisted = true;
                    result.RowsGenerated = 0;
                    result.Message = "Invoices already existed (concurrent generation detected). Loading existing rows.";
                }
                else if (saveRes.ErrorMessage?.Contains("Nothing to save") == true ||
                         saveRes.ErrorMessage?.Contains("No rows calculated") == true)
                {
                    result.Success = false;
                    result.Message = saveRes.ErrorMessage ?? "No invoice rows could be calculated for this owner and month. Please verify data in Company Invoicing.";
                    return result;
                }
                else
                {
                    result.Success = false;
                    result.Message = saveRes.ErrorMessage ?? "Failed to generate invoices.";
                    return result;
                }
            }
            else
            {
                result.RowsGenerated = saveRes.RowsInserted;
                result.Message = $"Generated {saveRes.RowsInserted} invoice row(s) for {groupOwnerName} / {cleanMonth}.";
            }
        }
        else
        {
            result.Message = $"Loaded existing invoice rows for {groupOwnerName} / {cleanMonth}.";
        }

        // 4. Load and return the Excel view for the resolved group owner + month
        try
        {
            result.ExcelView = await GetExcelViewAsync(groupOwnerCode, cleanMonth, ct);
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = $"Invoices generated but failed to load Excel view: {ex.Message}";
        }

        return result;
    }

    // ── SQL parameter helpers ─────────────────────────────────────────────────

    private static SqlParameter Param(string name, object? value)
        => new(name, value ?? DBNull.Value);

    private static SqlParameter ParamOrNull<T>(string name, T? value) where T : struct
        => new(name, value.HasValue ? (object)value.Value : DBNull.Value);

    private static SqlParameter ParamOrNull(string name, string? value, int maxLen = 0)
    {
        if (value is null) return new(name, DBNull.Value);
        if (maxLen > 0 && value.Length > maxLen) value = value.Substring(0, maxLen);
        return new(name, value);
    }

    // ── Email tracking ────────────────────────────────────────────────────────

    public async Task MarkInvoicesEmailedAsync(
        List<long>? codes, int? groupOwnerCode, string? month, string toEmail,
        string username, CancellationToken ct = default)
    {
        var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync(ct);

        string userLog = string.IsNullOrWhiteSpace(username) ? "System"
            : (username.Length > 20 ? username.Substring(0, 20) : username);
        string cleanTo = string.IsNullOrWhiteSpace(toEmail) ? ""
            : (toEmail.Length > 500 ? toEmail.Substring(0, 500) : toEmail.Trim());

        if (codes != null && codes.Count > 0)
        {
            var distinctCodes = codes.Distinct().ToList();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                UPDATE dbo.Profile_invoicing
                SET is_emailed = 1,
                    emailed_at = SYSUTCDATETIME(),
                    emailed_to = @to,
                    last_modified_by = @user,
                    last_modified_time = GETDATE()
                WHERE cmp_prof_invoice_code IN ({string.Join(",", distinctCodes)})";
            cmd.Parameters.Add(Param("@to", cleanTo));
            cmd.Parameters.Add(Param("@user", userLog));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        else if (groupOwnerCode.HasValue && groupOwnerCode.Value > 0 && !string.IsNullOrWhiteSpace(month))
        {
            string cleanMonth = month.Trim().Replace("-", "").ToUpperInvariant();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE dbo.Profile_invoicing
                SET is_emailed = 1,
                    emailed_at = SYSUTCDATETIME(),
                    emailed_to = @to,
                    last_modified_by = @user,
                    last_modified_time = GETDATE()
                WHERE (prfgrp_own_code = @grp OR prfown_code = @grp)
                  AND (REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m)";
            cmd.Parameters.Add(Param("@to", cleanTo));
            cmd.Parameters.Add(Param("@user", userLog));
            cmd.Parameters.Add(Param("@grp", groupOwnerCode.Value));
            cmd.Parameters.Add(Param("@m", cleanMonth));
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // ── Profile Payment Invoices (dbo.Profile_payment_invoices) ─────────────

    private static int ParseOwnerCodeFromActivityCode(string? activityCode)
    {
        if (string.IsNullOrWhiteSpace(activityCode)) return 0;
        var trimmed = activityCode.Trim();
        if (trimmed.StartsWith("COL-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("PAY-", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("INV-", StringComparison.OrdinalIgnoreCase))
        {
            var parts = trimmed.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsed))
                return parsed;
        }
        return int.TryParse(trimmed, out int direct) ? direct : 0;
    }

    public async Task<List<ProfilePaymentInvoiceDto>> GetProfilePaymentInvoicesAsync(
        string? month = null, int? prfgrpOwnCode = null, string? activityCode = null, CancellationToken ct = default)
    {
        var list = new List<ProfilePaymentInvoiceDto>();
        string cleanMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();
        string cleanActivity = (activityCode ?? "").Trim().ToUpperInvariant();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        await EnsureProfileLookupsCachedAsync(conn, ct);
        var ownersMap = _cachedOwners ?? new();

        using var cmd = conn.CreateCommand();
        string sql = @"
            SELECT
                p.payment_code,
                p.payment_date,
                RTRIM(p.month_year) AS month_year,
                p.detail,
                ISNULL(p.payment_amt, 0) AS payment_amt,
                p.vend_code,
                RTRIM(ISNULL(v.vend_name, '')) AS vend_name,
                CAST(p.activity_code AS VARCHAR(50)) AS activity_code,
                p.ccy,
                RTRIM(ISNULL(p.status, '')) AS status,
                p.remarks,
                RTRIM(p.insert_by) AS insert_by,
                p.insert_time,
                p.last_modified_by,
                p.last_modified_time,
                p.prfgrp_owner
            FROM dbo.Profile_payment_invoices p
            LEFT JOIN setups.vendors v ON v.vend_code = p.vend_code
            WHERE 1 = 1";

        if (!string.IsNullOrWhiteSpace(cleanMonth))
        {
            sql += " AND (REPLACE(RTRIM(p.month_year), '-', '') = @m OR RTRIM(p.month_year) = @m)";
            cmd.Parameters.Add(Param("@m", cleanMonth));
        }

        if (!string.IsNullOrWhiteSpace(cleanActivity))
        {
            sql += " AND UPPER(RTRIM(CAST(p.activity_code AS VARCHAR(50)))) = @actCode";
            cmd.Parameters.Add(Param("@actCode", cleanActivity));
        }

        sql += " ORDER BY p.payment_date DESC, p.payment_code DESC";
        cmd.CommandText = sql;

        using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            string actCode = rdr.IsDBNull(7) ? "" : rdr.GetString(7).Trim();
            int dbGrpOwner = rdr.IsDBNull(15) ? 0 : rdr.GetInt32(15);
            int ownerCode = dbGrpOwner > 0 ? dbGrpOwner : ParseOwnerCodeFromActivityCode(actCode);

            if (prfgrpOwnCode.HasValue && prfgrpOwnCode.Value > 0 && ownerCode != prfgrpOwnCode.Value)
                continue;

            string ownerName = ownerCode > 0 && ownersMap.TryGetValue(ownerCode, out var ownerInfo)
                ? ownerInfo.Name
                : (ownerCode > 0 ? $"Owner #{ownerCode}" : "");

            DateTime payDate = rdr.IsDBNull(1) ? DateTime.Today : rdr.GetDateTime(1);

            list.Add(new ProfilePaymentInvoiceDto
            {
                PaymentCode = rdr.GetInt32(0),
                PrfgrpOwnCode = ownerCode,
                GroupOwnerName = ownerName,
                ActivityCode = actCode,
                PaymentDate = payDate.ToString("yyyy-MM-dd"),
                MonthYear = rdr.IsDBNull(2) ? "" : rdr.GetString(2).Trim(),
                Detail = rdr.IsDBNull(3) ? "" : rdr.GetString(3).Trim(),
                PaymentAmt = rdr.IsDBNull(4) ? 0m : rdr.GetDecimal(4),
                VendCode = rdr.IsDBNull(5) ? null : rdr.GetInt32(5),
                VendName = rdr.IsDBNull(6) ? null : rdr.GetString(6).Trim(),
                Ccy = rdr.IsDBNull(8) ? null : rdr.GetInt32(8),
                Status = rdr.IsDBNull(9) ? null : rdr.GetString(9).Trim(),
                Remarks = rdr.IsDBNull(10) ? null : rdr.GetString(10).Trim(),
                InsertBy = rdr.IsDBNull(11) ? "" : rdr.GetString(11).Trim(),
                InsertTime = rdr.IsDBNull(12) ? DateTime.Now : rdr.GetDateTime(12),
                LastModifiedBy = rdr.IsDBNull(13) ? null : rdr.GetString(13).Trim(),
                LastModifiedTime = rdr.IsDBNull(14) ? null : rdr.GetDateTime(14)
            });
        }

        return list;
    }

    public async Task<ProfilePaymentInvoiceSaveResult> SaveProfilePaymentInvoicesAsync(
        ProfilePaymentInvoiceSaveRequest request, string? username, CancellationToken ct = default)
    {
        if (request?.Items == null || request.Items.Count == 0)
            return new ProfilePaymentInvoiceSaveResult { Success = false, Message = "No payment rows to save." };

        string insertUser = !string.IsNullOrWhiteSpace(username) ? username.Trim() : "Admin";
        if (insertUser.Length > 20) insertUser = insertUser.Substring(0, 20);
        string modUser = !string.IsNullOrWhiteSpace(username) ? username.Trim() : "Admin";
        if (modUser.Length > 50) modUser = modUser.Substring(0, 50);

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        await EnsureProfileLookupsCachedAsync(conn, ct);
        var ownersMap = _cachedOwners ?? new();

        using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Keep NumberControl ('PAY') synchronized with existing max payment_code
            using (var syncCmd = conn.CreateCommand())
            {
                syncCmd.Transaction = tx;
                syncCmd.CommandText = @"
                    IF NOT EXISTS (SELECT 1 FROM dbo.NumberControl WITH (UPDLOCK, HOLDLOCK) WHERE StageName = 'PAY')
                        INSERT INTO dbo.NumberControl (StageName, LastNo)
                        VALUES ('PAY', (SELECT ISNULL(MAX(payment_code), 0) FROM dbo.Profile_payment_invoices));
                    ELSE
                        UPDATE dbo.NumberControl WITH (UPDLOCK, ROWLOCK)
                        SET LastNo = (SELECT ISNULL(MAX(payment_code), 0) FROM dbo.Profile_payment_invoices)
                        WHERE StageName = 'PAY'
                          AND LastNo < (SELECT ISNULL(MAX(payment_code), 0) FROM dbo.Profile_payment_invoices);";
                await syncCmd.ExecuteNonQueryAsync(ct);
            }

            int savedCount = 0;
            var savedRows = new List<ProfilePaymentInvoiceDto>();
            // Track per-(OwnerCode, MonthYear) running counter within this transaction
            var nextCounterMap = new Dictionary<(int OwnerCode, string Month), int>();

            async Task<string> AllocateNextActivityCodeAsync(int grpOwnCode, string mYear)
            {
                var key = (grpOwnCode, mYear);
                string prefix = $"COL-{grpOwnCode}-{mYear}-";
                if (!nextCounterMap.TryGetValue(key, out int lastCounter))
                {
                    int maxExisting = 0;
                    using var cntCmd = conn.CreateCommand();
                    cntCmd.Transaction = tx;
                    cntCmd.CommandText = @"
                        SELECT CAST(activity_code AS VARCHAR(50))
                        FROM dbo.Profile_payment_invoices WITH (UPDLOCK, HOLDLOCK)
                        WHERE UPPER(RTRIM(CAST(activity_code AS VARCHAR(50)))) LIKE @prefix + '%'";
                    cntCmd.Parameters.Add(Param("@prefix", prefix));
                    using var cntRdr = await cntCmd.ExecuteReaderAsync(ct);
                    while (await cntRdr.ReadAsync(ct))
                    {
                        if (!cntRdr.IsDBNull(0))
                        {
                            string existingAct = cntRdr.GetString(0).Trim();
                            if (existingAct.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            {
                                string suffix = existingAct.Substring(prefix.Length);
                                if (int.TryParse(suffix, out int n) && n > maxExisting)
                                    maxExisting = n;
                            }
                        }
                    }
                    lastCounter = maxExisting;
                }
                int nextCounter = lastCounter + 1;
                nextCounterMap[key] = nextCounter;
                return $"{prefix}{nextCounter}";
            }

            foreach (var item in request.Items)
            {
                if (item.PrfgrpOwnCode <= 0)
                {
                    await tx.RollbackAsync(ct);
                    return new ProfilePaymentInvoiceSaveResult { Success = false, Message = "Valid Profile Group Owner is required for every payment row." };
                }

                string cleanMonth = (item.MonthYear ?? "").Trim().Replace("-", "").ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(cleanMonth))
                {
                    await tx.RollbackAsync(ct);
                    return new ProfilePaymentInvoiceSaveResult { Success = false, Message = "Month Year is required for every payment row." };
                }
                if (cleanMonth.Length > 7) cleanMonth = cleanMonth.Substring(0, 7);

                if (item.PaymentAmt <= 0)
                {
                    await tx.RollbackAsync(ct);
                    return new ProfilePaymentInvoiceSaveResult { Success = false, Message = "Payment Amount must be greater than 0." };
                }

                DateTime payDate = DateTime.Today;
                if (!string.IsNullOrWhiteSpace(item.PaymentDate) && DateTime.TryParse(item.PaymentDate, out var parsedDate))
                    payDate = parsedDate.Date;

                string detail = (item.Detail ?? "").Trim();
                if (detail.Length > 300) detail = detail.Substring(0, 300);

                string? remarks = string.IsNullOrWhiteSpace(item.Remarks) ? null : item.Remarks.Trim();
                if (remarks != null && remarks.Length > 300) remarks = remarks.Substring(0, 300);

                string activityCode;
                int paymentCode;
                if (item.PaymentCode.HasValue && item.PaymentCode.Value > 0)
                {
                    paymentCode = item.PaymentCode.Value;

                    // Preserve existing activity_code if same owner & month; otherwise allocate new COL-<owner>-<month>-<N>
                    string? existingAct = null;
                    int existingGrp = 0;
                    string existingMonth = "";
                    using (var chkCmd = conn.CreateCommand())
                    {
                        chkCmd.Transaction = tx;
                        chkCmd.CommandText = @"
                            SELECT CAST(activity_code AS VARCHAR(50)), ISNULL(prfgrp_owner, 0), REPLACE(RTRIM(month_year), '-', '')
                            FROM dbo.Profile_payment_invoices
                            WHERE payment_code = @pcode";
                        chkCmd.Parameters.Add(Param("@pcode", paymentCode));
                        using var chkRdr = await chkCmd.ExecuteReaderAsync(ct);
                        if (await chkRdr.ReadAsync(ct))
                        {
                            existingAct = chkRdr.IsDBNull(0) ? null : chkRdr.GetString(0).Trim();
                            existingGrp = chkRdr.IsDBNull(1) ? 0 : chkRdr.GetInt32(1);
                            existingMonth = chkRdr.IsDBNull(2) ? "" : chkRdr.GetString(2).Trim().ToUpperInvariant();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(existingAct) &&
                        (existingGrp == 0 || existingGrp == item.PrfgrpOwnCode) &&
                        string.Equals(existingMonth, cleanMonth, StringComparison.OrdinalIgnoreCase))
                    {
                        activityCode = existingAct;
                    }
                    else
                    {
                        activityCode = await AllocateNextActivityCodeAsync(item.PrfgrpOwnCode, cleanMonth);
                    }

                    using var updCmd = conn.CreateCommand();
                    updCmd.Transaction = tx;
                    updCmd.CommandText = @"
                        UPDATE dbo.Profile_payment_invoices
                        SET payment_date = @pdate,
                            month_year = @myear,
                            detail = @detail,
                            payment_amt = @amt,
                            vend_code = @vend,
                            activity_code = @act,
                            prfgrp_owner = @grpOwn,
                            remarks = @remarks,
                            last_modified_by = @modUser,
                            last_modified_time = GETDATE()
                        WHERE payment_code = @pcode";
                    updCmd.Parameters.Add(Param("@pdate", payDate));
                    updCmd.Parameters.Add(Param("@myear", cleanMonth));
                    updCmd.Parameters.Add(Param("@detail", detail));
                    updCmd.Parameters.Add(Param("@amt", item.PaymentAmt));
                    updCmd.Parameters.Add(ParamOrNull("@vend", item.VendCode));
                    updCmd.Parameters.Add(Param("@act", activityCode));
                    updCmd.Parameters.Add(Param("@grpOwn", item.PrfgrpOwnCode));
                    updCmd.Parameters.Add(ParamOrNull("@remarks", remarks));
                    updCmd.Parameters.Add(Param("@modUser", modUser));
                    updCmd.Parameters.Add(Param("@pcode", paymentCode));
                    await updCmd.ExecuteNonQueryAsync(ct);
                }
                else
                {
                    activityCode = await AllocateNextActivityCodeAsync(item.PrfgrpOwnCode, cleanMonth);

                    // Allocate next running PK from dbo.NumberControl ('PAY')
                    using (var seqCmd = conn.CreateCommand())
                    {
                        seqCmd.Transaction = tx;
                        seqCmd.CommandText = @"
                            UPDATE dbo.NumberControl WITH (UPDLOCK, ROWLOCK)
                            SET LastNo = LastNo + 1
                            OUTPUT INSERTED.LastNo
                            WHERE StageName = 'PAY';";
                        var seqObj = await seqCmd.ExecuteScalarAsync(ct);
                        paymentCode = Convert.ToInt32(seqObj);
                    }

                    using var insCmd = conn.CreateCommand();
                    insCmd.Transaction = tx;
                    insCmd.CommandText = @"
                        INSERT INTO dbo.Profile_payment_invoices
                        (
                            payment_code,
                            payment_date,
                            month_year,
                            detail,
                            payment_amt,
                            vend_code,
                            activity_code,
                            prfgrp_owner,
                            ccy,
                            exchange_rate,
                            status,
                            remarks,
                            insert_by,
                            insert_time,
                            last_modified_by,
                            last_modified_time
                        )
                        VALUES
                        (
                            @pcode,
                            @pdate,
                            @myear,
                            @detail,
                            @amt,
                            @vend,
                            @act,
                            @grpOwn,
                            2,
                            NULL,
                            'P',
                            @remarks,
                            @insUser,
                            GETDATE(),
                            @modUser,
                            GETDATE()
                        );";
                    insCmd.Parameters.Add(Param("@pcode", paymentCode));
                    insCmd.Parameters.Add(Param("@pdate", payDate));
                    insCmd.Parameters.Add(Param("@myear", cleanMonth));
                    insCmd.Parameters.Add(Param("@detail", detail));
                    insCmd.Parameters.Add(Param("@amt", item.PaymentAmt));
                    insCmd.Parameters.Add(ParamOrNull("@vend", item.VendCode));
                    insCmd.Parameters.Add(Param("@act", activityCode));
                    insCmd.Parameters.Add(Param("@grpOwn", item.PrfgrpOwnCode));
                    insCmd.Parameters.Add(ParamOrNull("@remarks", remarks));
                    insCmd.Parameters.Add(Param("@insUser", insertUser));
                    insCmd.Parameters.Add(Param("@modUser", modUser));
                    await insCmd.ExecuteNonQueryAsync(ct);
                }

                savedCount++;
                string ownerName = ownersMap.TryGetValue(item.PrfgrpOwnCode, out var ownerInfo)
                    ? ownerInfo.Name
                    : $"Owner #{item.PrfgrpOwnCode}";

                savedRows.Add(new ProfilePaymentInvoiceDto
                {
                    PaymentCode = paymentCode,
                    PrfgrpOwnCode = item.PrfgrpOwnCode,
                    GroupOwnerName = ownerName,
                    ActivityCode = activityCode,
                    PaymentDate = payDate.ToString("yyyy-MM-dd"),
                    MonthYear = cleanMonth,
                    Detail = detail,
                    PaymentAmt = item.PaymentAmt,
                    VendCode = item.VendCode,
                    Ccy = 2,
                    Status = "P",
                    Remarks = remarks,
                    InsertBy = insertUser,
                    InsertTime = DateTime.Now,
                    LastModifiedBy = modUser,
                    LastModifiedTime = DateTime.Now
                });
            }

            await tx.CommitAsync(ct);
            return new ProfilePaymentInvoiceSaveResult
            {
                Success = true,
                Message = $"{savedCount} payment record(s) saved successfully.",
                SavedCount = savedCount,
                SavedRows = savedRows
            };
        }
        catch (SqlException sqlEx) when (sqlEx.Number == 245 || sqlEx.Message.Contains("converting the varchar value", StringComparison.OrdinalIgnoreCase))
        {
            await tx.RollbackAsync(ct);
            return new ProfilePaymentInvoiceSaveResult
            {
                Success = false,
                Message = "Database column dbo.Profile_payment_invoices.activity_code is currently INT and cannot store 'INV-<OwnerCode>-<Month>'. Please run in SSMS: ALTER TABLE dbo.Profile_payment_invoices ALTER COLUMN activity_code VARCHAR(50) NULL;"
            };
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            return new ProfilePaymentInvoiceSaveResult
            {
                Success = false,
                Message = $"Failed to save payment records: {ex.Message}"
            };
        }
    }

    public async Task<(bool Success, string Message)> DeleteProfilePaymentInvoiceAsync(
        int paymentCode, CancellationToken ct = default)
    {
        if (paymentCode <= 0)
            return (false, "Invalid payment code.");

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM dbo.Profile_payment_invoices WHERE payment_code = @pcode";
        cmd.Parameters.Add(Param("@pcode", paymentCode));
        int affected = await cmd.ExecuteNonQueryAsync(ct);
        if (affected == 0)
            return (false, $"Payment #{paymentCode} not found.");

        return (true, $"Payment #{paymentCode} deleted.");
    }

    private static int GetMonthChronologicalSortKey(string? monthYear)
    {
        if (string.IsNullOrWhiteSpace(monthYear)) return 0;
        var clean = monthYear.Trim().Replace("-", "").ToUpperInvariant();
        if (clean.Length < 5) return 0;
        string mon = clean.Substring(0, 3);
        int m = mon switch
        {
            "JAN" => 1, "FEB" => 2, "MAR" => 3, "APR" => 4,
            "MAY" => 5, "JUN" => 6, "JUL" => 7, "AUG" => 8,
            "SEP" => 9, "OCT" => 10, "NOV" => 11, "DEC" => 12,
            _ => 0
        };
        if (m == 0) return 0;
        if (int.TryParse(clean.Substring(3), out int yy))
        {
            int fullYear = yy < 100 ? 2000 + yy : yy;
            return fullYear * 100 + m;
        }
        return 0;
    }

    public async Task<List<ProfilePaymentReportRowDto>> GetProfilePaymentReportAsync(
        string? month = null, int? prfgrpOwnCode = null, CancellationToken ct = default)
    {
        string cleanFilterMonth = (month ?? "").Trim().Replace("-", "").ToUpperInvariant();

        var conn = _db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        await EnsureProfileLookupsCachedAsync(conn, ct);
        var ownersMap = _cachedOwners ?? new();

        // 1. Load ALL saved total invoice amounts from dbo.profile_total_invoices
        var totalsByOwnerMonth = new Dictionary<(int OwnerCode, string Month), decimal>();
        using (var totCmd = conn.CreateCommand())
        {
            string totSql = @"
                SELECT prfgrp_own_code,
                       REPLACE(RTRIM(invoice_month), '-', '') AS clean_month,
                       ISNULL(total_invoice_amt, 0) AS total_invoice_amt
                FROM dbo.profile_total_invoices
                WHERE prfgrp_own_code IS NOT NULL AND prfgrp_own_code > 0";

            if (!string.IsNullOrWhiteSpace(cleanFilterMonth))
            {
                totSql += " AND (REPLACE(RTRIM(invoice_month), '-', '') = @m OR RTRIM(invoice_month) = @m)";
                totCmd.Parameters.Add(Param("@m", cleanFilterMonth));
            }
            if (prfgrpOwnCode.HasValue && prfgrpOwnCode.Value > 0)
            {
                totSql += " AND prfgrp_own_code = @grpOwn";
                totCmd.Parameters.Add(Param("@grpOwn", prfgrpOwnCode.Value));
            }

            totCmd.CommandText = totSql;
            using var totRdr = await totCmd.ExecuteReaderAsync(ct);
            while (await totRdr.ReadAsync(ct))
            {
                int oCode = totRdr.GetInt32(0);
                string mStr = totRdr.IsDBNull(1) ? "" : totRdr.GetString(1).Trim().ToUpperInvariant();
                decimal invAmt = totRdr.IsDBNull(2) ? 0m : totRdr.GetDecimal(2);
                if (oCode > 0 && !string.IsNullOrEmpty(mStr))
                {
                    totalsByOwnerMonth[(oCode, mStr)] = invAmt;
                }
            }
        }

        // 1b. Also include ALL processed (OwnerCode, Month) from dbo.Profile_invoicing (is_processed = 1)
        //     not yet saved in dbo.profile_total_invoices (e.g. legacy processed months shown in Processed & Email).
        var missingProcessedKeys = new List<(int OwnerCode, string Month)>();
        using (var procCmd = conn.CreateCommand())
        {
            string procSql = @"
                SELECT DISTINCT
                    COALESCE(NULLIF(pi.prfgrp_own_code, 0), pi.prfown_code) AS owner_code,
                    REPLACE(RTRIM(pi.invoice_month), '-', '') AS clean_month
                FROM dbo.Profile_invoicing pi
                WHERE ISNULL(pi.is_processed, 0) = 1
                  AND COALESCE(NULLIF(pi.prfgrp_own_code, 0), pi.prfown_code) > 0";

            if (!string.IsNullOrWhiteSpace(cleanFilterMonth))
            {
                procSql += " AND (REPLACE(RTRIM(pi.invoice_month), '-', '') = @m OR RTRIM(pi.invoice_month) = @m)";
                procCmd.Parameters.Add(Param("@m", cleanFilterMonth));
            }
            if (prfgrpOwnCode.HasValue && prfgrpOwnCode.Value > 0)
            {
                procSql += " AND (pi.prfgrp_own_code = @grpOwn OR pi.prfown_code = @grpOwn)";
                procCmd.Parameters.Add(Param("@grpOwn", prfgrpOwnCode.Value));
            }

            procCmd.CommandText = procSql;
            using var pRdr = await procCmd.ExecuteReaderAsync(ct);
            while (await pRdr.ReadAsync(ct))
            {
                int oCode = Convert.ToInt32(pRdr.GetValue(0));
                string mStr = pRdr.IsDBNull(1) ? "" : pRdr.GetString(1).Trim().ToUpperInvariant();
                if (oCode > 0 && !string.IsNullOrEmpty(mStr) && !totalsByOwnerMonth.ContainsKey((oCode, mStr)))
                {
                    missingProcessedKeys.Add((oCode, mStr));
                }
            }
        }

        foreach (var missingKey in missingProcessedKeys)
        {
            if (totalsByOwnerMonth.ContainsKey(missingKey))
                continue;

            // Fast path 1: check _processedProfilesCache if that month is already cached
            if (_processedProfilesCache.TryGetValue($"{missingKey.Month}_0", out var cachedProcMonth)
                && (DateTime.UtcNow - cachedProcMonth.CachedAt).TotalMinutes < 60)
            {
                var matched = cachedProcMonth.Data.FirstOrDefault(p => p.OwnerCode == missingKey.OwnerCode);
                if (matched != null)
                {
                    totalsByOwnerMonth[missingKey] = matched.TotalInvoice;
                    continue;
                }
            }

            // Fast path 2: check _paymentReportFallbackTotalsCache
            if (_paymentReportFallbackTotalsCache.TryGetValue(missingKey, out var cachedFallback)
                && (DateTime.UtcNow - cachedFallback.CachedAt).TotalMinutes < 60)
            {
                totalsByOwnerMonth[missingKey] = cachedFallback.TotalInvoice;
                continue;
            }

            // Exact Excel-Sheet-View fallback (matches Processed & Email tab 1:1)
            try
            {
                var view = await GetExcelViewAsync(
                    missingKey.OwnerCode,
                    missingKey.Month,
                    processedOnly: false,
                    specificOwnerCode: null,
                    ct: ct);

                decimal normalizedOtherSum = view.Rows
                    .Where(r => r.RowType != "Blank" && r.RowType != "StackHeader" && r.RowType != "ProjectHeader"
                                && r.IsIncluded == true && r.OtherCharge.HasValue && r.OtherCharge.Value > 0)
                    .Sum(r => r.OtherCharge!.Value);
                decimal normalizedTotalInvoice = view.ActualChargesSum + normalizedOtherSum;

                totalsByOwnerMonth[missingKey] = normalizedTotalInvoice;
                _paymentReportFallbackTotalsCache[missingKey] = (DateTime.UtcNow, normalizedTotalInvoice);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Payment report fallback warning for {missingKey.OwnerCode}/{missingKey.Month}: {ex.Message}");
            }
        }

        // 2. Load saved payment records ordered chronologically so running balance deducts cleanly
        var paymentsByOwnerMonth = new Dictionary<(int OwnerCode, string Month), List<(int PaymentCode, string ActivityCode, DateTime PayDate, decimal Amount, string Detail)>>();
        using (var payCmd = conn.CreateCommand())
        {
            string sql = @"
                SELECT
                    p.payment_code,
                    p.prfgrp_owner,
                    CAST(p.activity_code AS VARCHAR(50)) AS activity_code,
                    p.payment_date,
                    REPLACE(RTRIM(p.month_year), '-', '') AS clean_month,
                    ISNULL(p.payment_amt, 0) AS payment_amt,
                    ISNULL(p.detail, '') AS detail
                FROM dbo.Profile_payment_invoices p
                WHERE 1 = 1";

            if (!string.IsNullOrWhiteSpace(cleanFilterMonth))
            {
                sql += " AND (REPLACE(RTRIM(p.month_year), '-', '') = @m OR RTRIM(p.month_year) = @m)";
                payCmd.Parameters.Add(Param("@m", cleanFilterMonth));
            }

            sql += " ORDER BY p.payment_date ASC, p.payment_code ASC";
            payCmd.CommandText = sql;

            using var rdr = await payCmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                int pCode = rdr.GetInt32(0);
                int dbGrpOwn = rdr.IsDBNull(1) ? 0 : rdr.GetInt32(1);
                string actCode = rdr.IsDBNull(2) ? "" : rdr.GetString(2).Trim();
                int ownerCode = dbGrpOwn > 0 ? dbGrpOwn : ParseOwnerCodeFromActivityCode(actCode);

                if (prfgrpOwnCode.HasValue && prfgrpOwnCode.Value > 0 && ownerCode != prfgrpOwnCode.Value)
                    continue;

                DateTime payDate = rdr.IsDBNull(3) ? DateTime.Today : rdr.GetDateTime(3);
                string mStr = rdr.IsDBNull(4) ? "" : rdr.GetString(4).Trim().ToUpperInvariant();
                decimal payAmt = rdr.IsDBNull(5) ? 0m : rdr.GetDecimal(5);
                string detail = rdr.IsDBNull(6) ? "" : rdr.GetString(6).Trim();

                var key = (ownerCode, mStr);
                if (!paymentsByOwnerMonth.TryGetValue(key, out var list))
                {
                    list = new List<(int, string, DateTime, decimal, string)>();
                    paymentsByOwnerMonth[key] = list;
                }
                list.Add((pCode, actCode, payDate, payAmt, detail));
            }
        }

        // 3. Union ALL (OwnerCode, Month) keys across total invoices AND payments, then sort cleanly
        var allKeys = new HashSet<(int OwnerCode, string Month)>(totalsByOwnerMonth.Keys);
        foreach (var k in paymentsByOwnerMonth.Keys)
            allKeys.Add(k);

        string ResolveOwnerName(int code)
            => code > 0 && ownersMap.TryGetValue(code, out var info)
                ? info.Name
                : (code > 0 ? $"Owner #{code}" : "Unknown");

        var orderedKeys = allKeys
            .Select(k => (Key: k, OwnerName: ResolveOwnerName(k.OwnerCode)))
            .OrderBy(x => x.OwnerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Key.OwnerCode)
            .ThenBy(x => GetMonthChronologicalSortKey(x.Key.Month))
            .ThenBy(x => x.Key.Month, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 4. Emit report rows: unpaid owners show Total Invoice, Payment = 0, Balance = Total Invoice, ActivityCode = ""
        //    paid owners show ActivityCode and deduct payments chronologically per (Owner, Month)
        var report = new List<ProfilePaymentReportRowDto>(orderedKeys.Count);
        int? prevOwnerCode = null;

        foreach (var item in orderedKeys)
        {
            var key = item.Key;
            decimal totalInv = totalsByOwnerMonth.TryGetValue(key, out decimal invVal) ? invVal : 0m;

            if (!paymentsByOwnerMonth.TryGetValue(key, out var payList) || payList.Count == 0)
            {
                bool showOwner = prevOwnerCode != key.OwnerCode;
                prevOwnerCode = key.OwnerCode;

                report.Add(new ProfilePaymentReportRowDto
                {
                    PaymentCode = 0,
                    PrfgrpOwnCode = key.OwnerCode,
                    GroupOwnerName = item.OwnerName,
                    ShowOwnerName = showOwner,
                    ActivityCode = string.Empty,
                    MonthYear = key.Month,
                    InvoiceAmount = totalInv,
                    PaymentAmount = 0m,
                    Balance = totalInv,
                    PaymentDate = string.Empty,
                    Detail = string.Empty
                });
            }
            else
            {
                decimal runningBalance = totalInv;
                bool isFirstInMonth = true;

                foreach (var p in payList)
                {
                    bool showOwner = prevOwnerCode != key.OwnerCode;
                    prevOwnerCode = key.OwnerCode;
                    runningBalance -= p.Amount;

                    report.Add(new ProfilePaymentReportRowDto
                    {
                        PaymentCode = p.PaymentCode,
                        PrfgrpOwnCode = key.OwnerCode,
                        GroupOwnerName = item.OwnerName,
                        ShowOwnerName = showOwner,
                        ActivityCode = p.ActivityCode,
                        MonthYear = key.Month,
                        InvoiceAmount = isFirstInMonth ? totalInv : (decimal?)null,
                        PaymentAmount = p.Amount,
                        Balance = runningBalance,
                        PaymentDate = p.PayDate.ToString("yyyy-MM-dd"),
                        Detail = p.Detail
                    });

                    isFirstInMonth = false;
                }
            }
        }

        return report;
    }
}
