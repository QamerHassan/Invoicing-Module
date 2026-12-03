import React, { useState, useEffect, useCallback, useMemo } from 'react';
import {
  Plus,
  Save,
  RefreshCw,
  AlertTriangle,
  CheckCircle2,
  Trash2,
  CreditCard,
  FileBarChart2,
  Pencil,
  Lock,
  Search
} from 'lucide-react';
import { api } from '../api/client';
import { useMonth } from '../context/MonthContext';
import type {
  ProfileGroupOwnerDto,
  ProfilePaymentInvoiceDto,
  ProfilePaymentReportRowDto,
  VendorDto
} from '../types';
import { OwnerSearchSelect } from './OwnerSearchSelect';
import { formatMoney } from '../utils/format';

interface Props {
  groupOwners?: ProfileGroupOwnerDto[];
}

interface PaymentGridRow {
  localId: string;
  paymentCode: number | null;
  prfgrpOwnCode: number;
  groupOwnerName: string;
  activityCode: string;
  paymentDate: string;
  monthYear: string;
  detail: string;
  paymentAmt: string;
  vendCode: number | '';
  isNew: boolean;
  isDirty: boolean;
}

function getTodayIso(): string {
  const now = new Date();
  const y = now.getFullYear();
  const m = String(now.getMonth() + 1).padStart(2, '0');
  const d = String(now.getDate()).padStart(2, '0');
  return `${y}-${m}-${d}`;
}

function getMonthSortValue(m: string): number {
  const clean = (m || '').trim().replace('-', '').toUpperCase();
  if (clean.length < 5) return 0;
  const monMap: Record<string, number> = {
    JAN: 1, FEB: 2, MAR: 3, APR: 4, MAY: 5, JUN: 6,
    JUL: 7, AUG: 8, SEP: 9, OCT: 10, NOV: 11, DEC: 12
  };
  const mon = monMap[clean.slice(0, 3)] || 0;
  const yr = parseInt(clean.slice(3), 10);
  if (!mon || isNaN(yr)) return 0;
  return (yr < 100 ? 2000 + yr : yr) * 100 + mon;
}

export const ProfilePaymentsTab: React.FC<Props> = ({
  groupOwners = []
}) => {
  // Use availableMonths list ONLY for the in-row Month Year DDDW; NEVER link to header selectedMonth
  const { availableMonths } = useMonth();

  const [ownerCode, setOwnerCode] = useState<number | ''>('');
  const [ownersList, setOwnersList] = useState<ProfileGroupOwnerDto[]>(groupOwners);
  const [vendors, setVendors] = useState<VendorDto[]>([]);
  const [rows, setRows] = useState<PaymentGridRow[]>([]);
  const [saving, setSaving] = useState(false);
  const [isEditMode, setIsEditMode] = useState(false);
  const [retrieveCode, setRetrieveCode] = useState('');
  const [retrieving, setRetrieving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [successMsg, setSuccessMsg] = useState<string | null>(null);

  // Bottom Report state (read-only, all owners & all months by default)
  const [reportRows, setReportRows] = useState<ProfilePaymentReportRowDto[]>([]);
  const [reportLoading, setReportLoading] = useState(false);
  const [reportBalanceFilter, setReportBalanceFilter] = useState<'all' | 'pending'>('all');

  useEffect(() => {
    if (groupOwners && groupOwners.length > 0) {
      setOwnersList(groupOwners);
    }
  }, [groupOwners]);

  // Load vendors (setups.vendors) and fallback group owners on mount
  useEffect(() => {
    let active = true;
    api.getVendors()
      .then(v => {
        if (active) setVendors(Array.isArray(v) ? v : []);
      })
      .catch(err => console.warn('Failed to load vendors:', err));

    if (!groupOwners || groupOwners.length === 0) {
      api.getProfileGroupOwners()
        .then(o => {
          if (active && Array.isArray(o)) setOwnersList(o);
        })
        .catch(() => {});
    }

    return () => { active = false; };
  }, []);

  // Month options for in-row Month Year DDDW (latest first)
  const monthOptions = useMemo(() => {
    const set = new Set<string>();
    (availableMonths || []).forEach(m => {
      if (m) set.add(m.trim().replace('-', '').toUpperCase());
    });
    reportRows.forEach(r => {
      if (r.monthYear) set.add(r.monthYear.trim().replace('-', '').toUpperCase());
    });
    rows.forEach(r => {
      if (r.monthYear) set.add(r.monthYear.trim().replace('-', '').toUpperCase());
    });
    if (set.size === 0) {
      ['NOV26', 'OCT26', 'SEP26', 'AUG26'].forEach(m => set.add(m));
    }
    return Array.from(set).sort((a, b) => getMonthSortValue(b) - getMonthSortValue(a));
  }, [availableMonths, reportRows, rows]);

  // Default Received By vendor = Silmun
  const defaultSilmunVendCode = useMemo<number | ''>(() => {
    const silmun = vendors.find(v => v.vendName?.trim().toLowerCase() === 'silmun')
      || vendors.find(v => v.vendCode === 1);
    if (silmun) return silmun.vendCode;
    return vendors.length > 0 ? vendors[0].vendCode : 1;
  }, [vendors]);

  const flashSuccess = (msg: string) => {
    setSuccessMsg(msg);
    setTimeout(() => setSuccessMsg(null), 5000);
  };

  const mapDtoToRow = (dto: ProfilePaymentInvoiceDto): PaymentGridRow => ({
    localId: `saved_${dto.paymentCode}`,
    paymentCode: dto.paymentCode,
    prfgrpOwnCode: dto.prfgrpOwnCode,
    groupOwnerName: dto.groupOwnerName || `Owner #${dto.prfgrpOwnCode}`,
    activityCode: dto.activityCode || '',
    paymentDate: dto.paymentDate || getTodayIso(),
    monthYear: (dto.monthYear || '').trim().toUpperCase(),
    detail: dto.detail || '',
    paymentAmt: dto.paymentAmt != null ? String(dto.paymentAmt) : '0',
    vendCode: dto.vendCode ?? defaultSilmunVendCode,
    isNew: false,
    isDirty: false
  });

  const loadReport = useCallback(async () => {
    setReportLoading(true);
    const selectedOwner = ownerCode !== '' ? Number(ownerCode) : undefined;
    try {
      // All months by default; filtered by Profile G. Owner if selected above
      const data = await api.getProfilePaymentReport(undefined, selectedOwner);
      setReportRows(Array.isArray(data) ? data : []);
    } catch (e) {
      console.warn('Failed to load payment report:', e);
    } finally {
      setReportLoading(false);
    }
  }, [ownerCode]);

  useEffect(() => {
    loadReport();
  }, [loadReport]);

  const handleRefresh = async () => {
    setError(null);
    setSuccessMsg(null);
    setRows([]);
    setIsEditMode(false);
    setRetrieveCode('');
    await loadReport();
  };

  const handleRetrieveByActivityCode = async (overrideCode?: string) => {
    const targetCode = (overrideCode ?? retrieveCode).trim().toUpperCase();
    if (!targetCode) {
      setError('Please enter an Activity Code (e.g. COL-5-OCT26-1) to retrieve.');
      return;
    }

    setError(null);
    setRetrieving(true);
    if (overrideCode !== undefined) {
      setRetrieveCode(targetCode);
    }
    try {
      const data = await api.getProfilePaymentInvoices(undefined, undefined, targetCode);
      const list = Array.isArray(data) ? data : [];
      if (list.length === 0) {
        setError(`No saved payment found for Activity Code "${targetCode}".`);
        return;
      }
      setRows(list.map(mapDtoToRow));
      setIsEditMode(false);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to retrieve payment by Activity Code.');
    } finally {
      setRetrieving(false);
    }
  };

  const handleAddPayment = () => {
    setError(null);
    if (ownerCode === '' || Number(ownerCode) <= 0) {
      setError('Please select a Profile G. Owner first before clicking + Add Payment.');
      return;
    }

    const codeNum = Number(ownerCode);
    const matchedOwner = ownersList.find(o => o.prfOwnCode === codeNum);
    const ownerName = matchedOwner?.profileName?.trim() || `Owner #${codeNum}`;

    const newRow: PaymentGridRow = {
      localId: `new_${Date.now()}_${Math.random().toString(36).slice(2, 7)}`,
      paymentCode: null,
      prfgrpOwnCode: codeNum,
      groupOwnerName: ownerName,
      activityCode: `COL-${codeNum}-...-Auto`,
      paymentDate: getTodayIso(),
      monthYear: '',
      detail: '',
      paymentAmt: '',
      vendCode: defaultSilmunVendCode,
      isNew: true,
      isDirty: true
    };

    setRows(prev => [newRow, ...prev]);
  };

  const updateRowField = <K extends keyof PaymentGridRow>(
    localId: string,
    field: K,
    value: PaymentGridRow[K]
  ) => {
    setRows(prev =>
      prev.map(r => {
        if (r.localId !== localId) return r;
        const updated: PaymentGridRow = {
          ...r,
          [field]: value,
          isDirty: true
        };
        if (field === 'monthYear') {
          const cm = String(value || '').trim().replace('-', '').toUpperCase();
          updated.monthYear = cm;
          if (updated.isNew) {
            updated.activityCode = cm ? `COL-${updated.prfgrpOwnCode}-${cm}-Auto` : `COL-${updated.prfgrpOwnCode}-...-Auto`;
          }
        }
        return updated;
      })
    );
  };

  const handleRemoveOrDelete = async (row: PaymentGridRow) => {
    if (row.isNew) {
      setRows(prev => prev.filter(r => r.localId !== row.localId));
      return;
    }
    if (!row.paymentCode) return;
    if (!window.confirm(`Delete saved payment #${row.paymentCode} (${row.activityCode || row.groupOwnerName}, ${formatMoney(Number(row.paymentAmt) || 0)})?`)) {
      return;
    }
    setError(null);
    try {
      await api.deleteProfilePaymentInvoice(row.paymentCode);
      setRows(prev => prev.filter(r => r.localId !== row.localId));
      setIsEditMode(false);
      setRetrieveCode('');
      await loadReport();
      flashSuccess(`Payment ${row.activityCode || `#${row.paymentCode}`} deleted.`);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to delete payment record.');
    }
  };

  const dirtyRows = useMemo(() => rows.filter(r => r.isNew || r.isDirty), [rows]);

  const handleSave = async () => {
    if (dirtyRows.length === 0 || saving) return;
    setError(null);

    for (const r of dirtyRows) {
      const cleanM = r.monthYear.trim().replace('-', '').toUpperCase();
      if (!cleanM) {
        setError(`Please select Mnth Year from dropdown for ${r.groupOwnerName}.`);
        return;
      }
      const amt = parseFloat(r.paymentAmt);
      if (isNaN(amt) || amt <= 0) {
        setError(`Please enter a valid Amount (> 0) for ${r.groupOwnerName}.`);
        return;
      }
      if (!r.paymentDate) {
        setError(`Date is required for ${r.groupOwnerName}.`);
        return;
      }
    }

    setSaving(true);
    try {
      const res = await api.saveProfilePaymentInvoices({
        items: dirtyRows.map(r => ({
          paymentCode: r.paymentCode,
          prfgrpOwnCode: r.prfgrpOwnCode,
          paymentDate: r.paymentDate,
          monthYear: r.monthYear.trim().replace('-', '').toUpperCase(),
          detail: r.detail.trim(),
          paymentAmt: parseFloat(r.paymentAmt),
          vendCode: r.vendCode !== '' ? Number(r.vendCode) : null
        }))
      });

      if (!res.success) {
        setError(res.message || 'Failed to save payment records.');
        return;
      }

      const savedCodes = (res.savedRows || []).map(s => s.activityCode).filter(Boolean).join(', ');

      // Clear top table completely after Save (until retrieved by Activity Code)
      setRows([]);
      setIsEditMode(false);
      setRetrieveCode('');
      await loadReport();
      flashSuccess(
        savedCodes
          ? `${res.savedCount} payment(s) saved (${savedCodes}).`
          : (res.message || `${res.savedCount} payment(s) saved successfully!`)
      );
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to save payment records.');
    } finally {
      setSaving(false);
    }
  };

  const topGridTotalAmount = useMemo(() => {
    return rows.reduce((sum, r) => {
      const n = parseFloat(r.paymentAmt);
      return sum + (isNaN(n) ? 0 : n);
    }, 0);
  }, [rows]);

  const filteredReportRows = useMemo(() => {
    if (reportBalanceFilter === 'all') {
      return reportRows;
    }

    // Track ending balance per (Owner, Month) so $0.00 settled months (single or multi-payment) are excluded
    const monthEndBalance = new Map<string, number>();
    for (const rr of reportRows) {
      monthEndBalance.set(`${rr.prfgrpOwnCode}_${rr.monthYear}`, rr.balance);
    }

    const filtered = reportRows.filter(rr => {
      const endBal = monthEndBalance.get(`${rr.prfgrpOwnCode}_${rr.monthYear}`) ?? rr.balance;
      return Math.abs(endBal) >= 0.01 && Math.abs(rr.balance) >= 0.01;
    });

    // Recompute first-row owner name visibility for the filtered list
    return filtered.map((rr, idx) => ({
      ...rr,
      showOwnerName: idx === 0 || filtered[idx - 1].prfgrpOwnCode !== rr.prfgrpOwnCode
    }));
  }, [reportRows, reportBalanceFilter]);

  const totalReportInvoice = useMemo(() => {
    return filteredReportRows.reduce((sum, r) => sum + (r.invoiceAmount ?? 0), 0);
  }, [filteredReportRows]);

  const totalReportPayment = useMemo(() => {
    return filteredReportRows.reduce((sum, r) => sum + (r.paymentAmount || 0), 0);
  }, [filteredReportRows]);

  const totalReportBalance = useMemo(() => {
    return totalReportInvoice - totalReportPayment;
  }, [totalReportInvoice, totalReportPayment]);

  return (
    <div style={{ flex: 1, minHeight: 0, padding: '4px', display: 'flex', flexDirection: 'column', gap: '6px', overflow: 'hidden' }}>
      {/* ── Top Toolbar ── */}
      <div className="compact-toolbar" style={{
        minHeight: '38px',
        padding: '4px 10px',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'space-between',
        flexWrap: 'wrap',
        gap: '8px',
        background: 'var(--bg-surface)',
        border: '1px solid var(--border-subtle)',
        borderRadius: 'var(--radius-sm, 4px)',
        flexShrink: 0
      }}>
        {/* Left Side: Profile G. Owner DDDW + Refresh */}
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
            <span style={{ fontSize: '0.78rem', color: 'var(--text-primary)', fontWeight: 800, whiteSpace: 'nowrap' }}>
              Profile G. Owner:
            </span>
            <div style={{ width: '235px' }}>
              <OwnerSearchSelect
                owners={ownersList}
                value={ownerCode}
                onChange={(val) => {
                  setOwnerCode(val);
                  setError(null);
                  if (val === '') {
                    setRows(prev => prev.filter(r => !r.isNew));
                  } else {
                    const numVal = Number(val);
                    setRows(prev => prev.filter(r => !r.isNew || r.prfgrpOwnCode === numVal));
                  }
                }}
                allowAll={true}
                placeholder="All Owners (Select to Add)"
                emptyMessage="No profile group owners found"
                compact={true}
              />
            </div>
          </div>

          <button
            type="button"
            onClick={handleRefresh}
            disabled={reportLoading || saving}
            className="btn-secondary"
            style={{
              height: '28px',
              padding: '0 9px',
              fontSize: '0.76rem',
              fontWeight: 700,
              borderRadius: '5px',
              display: 'inline-flex',
              alignItems: 'center',
              gap: '4px'
            }}
            title="Clear top grid & Refresh Report"
          >
            <RefreshCw size={13} className={reportLoading ? 'animate-spin' : ''} />
            <span>Refresh</span>
          </button>
        </div>

        {/* Right Side: Activity Code Retrieve (left of Edit) + Edit + Add Payment + Save */}
        <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
          {/* Retrieve by Activity Code */}
          <div style={{ display: 'inline-flex', alignItems: 'center', gap: '4px' }}>
            <div style={{ position: 'relative', display: 'inline-flex', alignItems: 'center' }}>
              <Search size={12} style={{ position: 'absolute', left: '7px', color: 'var(--text-muted)', pointerEvents: 'none' }} />
              <input
                type="text"
                value={retrieveCode}
                onChange={e => {
                  const val = e.target.value.toUpperCase();
                  setRetrieveCode(val);
                  if (!val.trim()) {
                    setRows(prev => prev.filter(r => r.isNew));
                    setIsEditMode(false);
                    setError(null);
                  }
                }}
                onKeyDown={e => {
                  if (e.key === 'Enter') {
                    e.preventDefault();
                    handleRetrieveByActivityCode();
                  }
                }}
                placeholder="Activity Code (COL-...)"
                style={{
                  width: '185px',
                  height: '30px',
                  padding: '2px 8px 2px 24px',
                  borderRadius: '6px',
                  border: '1.5px solid var(--border-medium, var(--border-subtle))',
                  background: 'var(--bg-base)',
                  color: 'var(--text-primary)',
                  fontSize: '0.78rem',
                  fontFamily: 'var(--font-mono)',
                  fontWeight: 700,
                  textTransform: 'uppercase',
                  boxSizing: 'border-box'
                }}
              />
            </div>
            <button
              type="button"
              onClick={() => handleRetrieveByActivityCode()}
              disabled={retrieving || !retrieveCode.trim()}
              className="btn-secondary"
              style={{
                height: '30px',
                padding: '0 10px',
                fontSize: '0.76rem',
                fontWeight: 700,
                borderRadius: '6px',
                cursor: retrieving || !retrieveCode.trim() ? 'not-allowed' : 'pointer',
                opacity: !retrieveCode.trim() ? 0.6 : 1
              }}
              title="Retrieve saved payment by Activity Code"
            >
              {retrieving ? 'Loading...' : 'Retrieve'}
            </button>
          </div>

          {/* Edit Lock Toggle */}
          <button
            type="button"
            onClick={async () => {
              if (isEditMode && rows.some(r => !r.isNew && r.isDirty)) {
                if (!window.confirm('Discard unsaved edits to existing payment rows and lock them again?')) {
                  return;
                }
                setIsEditMode(false);
                if (retrieveCode.trim()) {
                  await handleRetrieveByActivityCode(retrieveCode.trim());
                } else {
                  setRows(prev => prev.filter(r => r.isNew));
                }
                return;
              }
              setIsEditMode(prev => !prev);
            }}
            disabled={saving}
            style={{
              height: '30px',
              padding: '0 11px',
              fontSize: '0.8rem',
              fontWeight: 800,
              borderRadius: '6px',
              border: isEditMode ? '1.5px solid #d97706' : '1.5px solid var(--border-medium, var(--border-subtle))',
              background: isEditMode ? 'rgba(245, 158, 11, 0.16)' : 'var(--bg-base)',
              color: isEditMode ? '#d97706' : 'var(--text-primary)',
              cursor: saving ? 'not-allowed' : 'pointer',
              display: 'inline-flex',
              alignItems: 'center',
              gap: '6px',
              transition: 'all 0.15s ease'
            }}
            title={isEditMode ? 'Retrieved row unlocked for editing — click to lock again' : 'Retrieved rows are frozen — click Edit to unlock'}
          >
            <input
              type="checkbox"
              checked={isEditMode}
              readOnly
              style={{ width: '13px', height: '13px', accentColor: '#d97706', pointerEvents: 'none', margin: 0 }}
            />
            {isEditMode ? <Pencil size={13} /> : <Lock size={13} />}
            <span>Edit</span>
          </button>

          {/* + Add Payment */}
          <button
            type="button"
            onClick={handleAddPayment}
            disabled={saving}
            style={{
              height: '30px',
              padding: '0 12px',
              fontSize: '0.8rem',
              fontWeight: 800,
              borderRadius: '6px',
              border: 'none',
              background: 'linear-gradient(135deg, #4f46e5 0%, #3730a3 100%)',
              color: '#ffffff',
              cursor: saving ? 'not-allowed' : 'pointer',
              display: 'inline-flex',
              alignItems: 'center',
              gap: '5px',
              boxShadow: '0 2px 5px rgba(79, 70, 229, 0.3)'
            }}
            title="Insert a new payment entry below for the selected Profile G. Owner"
          >
            <Plus size={15} />
            <span>Add Payment</span>
          </button>

          {/* Save */}
          <button
            type="button"
            onClick={handleSave}
            disabled={dirtyRows.length === 0 || saving}
            style={{
              height: '30px',
              padding: '0 14px',
              fontSize: '0.8rem',
              fontWeight: 800,
              borderRadius: '6px',
              border: dirtyRows.length > 0 ? 'none' : '1px solid var(--border-subtle)',
              background: dirtyRows.length > 0
                ? 'linear-gradient(135deg, #059669 0%, #047857 100%)'
                : 'var(--bg-secondary)',
              color: dirtyRows.length > 0 ? '#ffffff' : 'var(--text-muted)',
              cursor: dirtyRows.length > 0 && !saving ? 'pointer' : 'not-allowed',
              display: 'inline-flex',
              alignItems: 'center',
              gap: '5px',
              boxShadow: dirtyRows.length > 0 ? '0 2px 5px rgba(5, 150, 105, 0.3)' : 'none'
            }}
          >
            <Save size={14} />
            <span>{saving ? 'Saving...' : `Save${dirtyRows.length > 0 ? ` (${dirtyRows.length})` : ''}`}</span>
          </button>
        </div>
      </div>

      {/* ── Status Banners ── */}
      {error && (
        <div style={{
          padding: '7px 12px',
          background: 'rgba(239, 68, 68, 0.1)',
          border: '1px solid rgba(239, 68, 68, 0.3)',
          borderRadius: '5px',
          fontSize: '0.78rem',
          fontWeight: 600,
          color: '#ef4444',
          display: 'flex',
          alignItems: 'center',
          gap: '7px',
          flexShrink: 0
        }}>
          <AlertTriangle size={15} style={{ flexShrink: 0 }} />
          <span>{error}</span>
        </div>
      )}

      {successMsg && (
        <div style={{
          padding: '7px 12px',
          background: 'rgba(16, 185, 129, 0.12)',
          border: '1px solid rgba(16, 185, 129, 0.35)',
          borderRadius: '5px',
          fontSize: '0.78rem',
          fontWeight: 700,
          color: '#10b981',
          display: 'flex',
          alignItems: 'center',
          gap: '7px',
          flexShrink: 0
        }}>
          <CheckCircle2 size={15} style={{ flexShrink: 0 }} />
          <span>{successMsg}</span>
        </div>
      )}

      {/* ── Payments Entry & Retrieve Table (Top 50%) ── */}
      <div style={{
        flex: '1 1 0',
        minHeight: 0,
        background: 'var(--bg-surface)',
        border: '1px solid var(--border-subtle)',
        borderRadius: 'var(--radius-md, 6px)',
        overflow: 'auto',
        position: 'relative'
      }}>
        {rows.length === 0 ? (
          <div style={{
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
            justifyContent: 'center',
            height: '100%',
            color: 'var(--text-muted)',
            gap: '8px',
            padding: '1.5rem'
          }}>
            <CreditCard size={34} style={{ opacity: 0.35 }} />
            <div style={{ fontSize: '0.88rem', fontWeight: 700 }}>
              Ready for Payment Entry or Retrieval
            </div>
            <div style={{ fontSize: '0.76rem', textAlign: 'center' }}>
              Select a <b>Profile G. Owner</b> and click <b>+ Add Payment</b> to add a row, or enter an <b>Activity Code</b> above (or click one in the Report below) to retrieve a saved payment.
            </div>
          </div>
        ) : (
          <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: '0.94rem', textAlign: 'left' }}>
            <thead style={{
              position: 'sticky',
              top: 0,
              zIndex: 2,
              background: 'var(--bg-surface-elevated, var(--bg-surface))',
              borderBottom: '2px solid var(--border-subtle)'
            }}>
              <tr style={{ height: '52px', color: 'var(--text-muted)', fontSize: '0.78rem', textTransform: 'uppercase', letterSpacing: '0.03em' }}>
                <th style={{ padding: '6px 10px 7px', width: '68px', textAlign: 'center', verticalAlign: 'bottom' }}>Pay #</th>
                <th style={{ padding: '6px 10px 7px', minWidth: '185px', verticalAlign: 'bottom' }}>PO (Profile Owner)</th>
                <th style={{ padding: '6px 10px 7px', width: '180px', verticalAlign: 'bottom' }}>Activity Code</th>
                <th style={{ padding: '6px 10px 7px', width: '150px', verticalAlign: 'bottom' }}>Date</th>
                <th style={{ padding: '6px 10px 7px', width: '130px', verticalAlign: 'bottom' }}>Mnth Year</th>
                <th style={{ padding: '6px 10px 7px', minWidth: '200px', verticalAlign: 'bottom' }}>Details</th>
                <th style={{ padding: '4px 10px 6px', width: '175px', textAlign: 'right', verticalAlign: 'bottom' }}>
                  <div style={{ display: 'flex', flexDirection: 'column', alignItems: 'flex-end', gap: '2px', lineHeight: 1.1 }}>
                    <span
                      title="Live runtime sum of Amount rows below"
                      style={{
                        fontSize: '1.12rem',
                        fontWeight: 900,
                        color: '#065f46',
                        fontFamily: 'var(--font-mono)',
                        letterSpacing: '-0.02em',
                        textTransform: 'none'
                      }}
                    >
                      {formatMoney(topGridTotalAmount)}
                    </span>
                    <span>Amount</span>
                  </div>
                </th>
                <th style={{ padding: '6px 10px 7px', width: '185px', verticalAlign: 'bottom' }}>Received By</th>
                <th style={{ padding: '6px 10px 7px', width: '64px', textAlign: 'center', verticalAlign: 'bottom' }}>Action</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((r, idx) => {
                const isLocked = !r.isNew && !isEditMode;
                const rowBg = r.isNew
                  ? 'rgba(79, 70, 229, 0.05)'
                  : r.isDirty
                    ? 'rgba(245, 158, 11, 0.06)'
                    : idx % 2 === 0
                      ? 'transparent'
                      : 'rgba(0, 0, 0, 0.015)';
                const inputBg = isLocked ? 'var(--bg-secondary, rgba(0, 0, 0, 0.03))' : 'var(--bg-base)';

                return (
                  <tr
                    key={r.localId}
                    style={{
                      height: '58px',
                      borderBottom: '1px solid var(--border-subtle)',
                      background: rowBg
                    }}
                  >
                    {/* Payment Code */}
                    <td style={{ padding: '6px 10px', textAlign: 'center', fontFamily: 'var(--font-mono)', fontSize: '0.9rem', fontWeight: 800, color: r.isNew ? '#4f46e5' : 'var(--text-muted)' }}>
                      {r.paymentCode ? `#${r.paymentCode}` : 'NEW'}
                    </td>

                    {/* PO: Profile Owner Name */}
                    <td style={{ padding: '6px 10px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '7px' }}>
                        <span style={{ fontWeight: 800, color: 'var(--text-primary)', fontSize: '0.98rem' }}>
                          {r.groupOwnerName}
                        </span>
                        <span style={{
                          fontSize: '0.76rem',
                          padding: '2px 6px',
                          borderRadius: '4px',
                          background: 'rgba(79, 70, 229, 0.1)',
                          color: '#4f46e5',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 800
                        }}>
                          #{r.prfgrpOwnCode}
                        </span>
                      </div>
                    </td>

                    {/* Activity Code */}
                    <td style={{ padding: '6px 10px' }}>
                      <span style={{
                        display: 'inline-block',
                        padding: '4px 10px',
                        borderRadius: '5px',
                        background: r.isNew ? 'rgba(99, 102, 241, 0.12)' : 'rgba(59, 130, 246, 0.1)',
                        color: r.isNew ? '#4f46e5' : '#2563eb',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 800,
                        fontSize: '0.88rem',
                        whiteSpace: 'nowrap'
                      }}
                        title={r.isNew ? 'Running PAY code generated automatically on Save' : 'Saved Activity Code'}
                      >
                        {r.activityCode}
                      </span>
                    </td>

                    {/* Date */}
                    <td style={{ padding: '6px 8px' }}>
                      <input
                        type="date"
                        value={r.paymentDate}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'paymentDate', e.target.value)}
                        style={{
                          width: '100%',
                          height: '38px',
                          padding: '4px 8px',
                          borderRadius: '5px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.92rem',
                          fontWeight: 700,
                          fontFamily: 'var(--font-mono)',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.95 : 1
                        }}
                      />
                    </td>

                    {/* Mnth Year DDDW */}
                    <td style={{ padding: '6px 8px' }}>
                      <select
                        value={r.monthYear}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'monthYear', e.target.value)}
                        style={{
                          width: '100%',
                          height: '38px',
                          padding: '4px 8px',
                          borderRadius: '5px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.92rem',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 800,
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'pointer',
                          opacity: isLocked ? 0.95 : 1
                        }}
                      >
                        <option value="">-- Month --</option>
                        {monthOptions.map(m => (
                          <option key={m} value={m}>{m}</option>
                        ))}
                      </select>
                    </td>

                    {/* Details */}
                    <td style={{ padding: '6px 8px' }}>
                      <input
                        type="text"
                        value={r.detail}
                        maxLength={300}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'detail', e.target.value)}
                        placeholder={isLocked ? '' : 'Enter payment details...'}
                        style={{
                          width: '100%',
                          height: '38px',
                          padding: '4px 10px',
                          borderRadius: '5px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.95rem',
                          fontWeight: 600,
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.95 : 1
                        }}
                      />
                    </td>

                    {/* Amount (no spinner arrows, bold dark green) */}
                    <td style={{ padding: '6px 8px' }}>
                      <input
                        type="text"
                        inputMode="decimal"
                        value={r.paymentAmt}
                        disabled={isLocked}
                        onChange={e => {
                          const raw = e.target.value.replace(/,/g, '');
                          if (raw === '' || /^\d*(\.\d*)?$/.test(raw)) {
                            updateRowField(r.localId, 'paymentAmt', raw);
                          }
                        }}
                        placeholder="0.00"
                        style={{
                          width: '100%',
                          height: '40px',
                          padding: '4px 10px',
                          borderRadius: '5px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: '#065f46',
                          fontSize: '1.22rem',
                          fontWeight: 900,
                          fontFamily: 'var(--font-mono)',
                          letterSpacing: '-0.02em',
                          textAlign: 'right',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: 1
                        }}
                      />
                    </td>

                    {/* Received By (vend_code DDDW from setups.vendors, default Silmun) */}
                    <td style={{ padding: '6px 8px' }}>
                      <select
                        value={r.vendCode}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'vendCode', e.target.value ? Number(e.target.value) : '')}
                        style={{
                          width: '100%',
                          height: '38px',
                          padding: '4px 8px',
                          borderRadius: '5px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.92rem',
                          fontWeight: 700,
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'pointer',
                          opacity: isLocked ? 0.95 : 1
                        }}
                      >
                        <option value="">-- Select Vendor --</option>
                        {vendors.map(v => (
                          <option key={v.vendCode} value={v.vendCode}>
                            {v.vendName}
                          </option>
                        ))}
                      </select>
                    </td>

                    {/* Action */}
                    <td style={{ padding: '6px 8px', textAlign: 'center' }}>
                      <button
                        type="button"
                        onClick={() => handleRemoveOrDelete(r)}
                        disabled={isLocked}
                        title={isLocked ? 'Click Edit above to unlock & delete' : r.isNew ? 'Remove draft row' : 'Delete saved payment'}
                        style={{
                          background: isLocked ? 'transparent' : 'rgba(239, 68, 68, 0.08)',
                          border: isLocked ? '1px solid transparent' : '1px solid rgba(239, 68, 68, 0.25)',
                          color: isLocked ? 'var(--text-muted)' : '#ef4444',
                          borderRadius: '5px',
                          padding: '7px 9px',
                          cursor: isLocked ? 'not-allowed' : 'pointer',
                          opacity: isLocked ? 0.35 : 1,
                          display: 'inline-flex',
                          alignItems: 'center',
                          justifyContent: 'center'
                        }}
                      >
                        <Trash2 size={16} />
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>

      {/* ── Bottom Read-Only Payment Balance Report (Bottom 50%) ── */}
      <div style={{
        flex: '1 1 0',
        minHeight: 0,
        background: 'var(--bg-surface)',
        border: '1px solid var(--border-subtle)',
        borderRadius: 'var(--radius-md, 6px)',
        display: 'flex',
        flexDirection: 'column',
        overflow: 'hidden'
      }}>
        {/* Report Header Bar */}
        <div style={{
          padding: '8px 12px',
          background: 'var(--bg-surface-elevated, var(--bg-secondary))',
          borderBottom: '1px solid var(--border-subtle)',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          flexWrap: 'wrap',
          gap: '10px',
          flexShrink: 0
        }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '7px' }}>
            <FileBarChart2 size={16} color="#4f46e5" />
            <span style={{ fontSize: '0.9rem', fontWeight: 800, color: 'var(--text-primary)' }}>
              Report
            </span>
            <span style={{ fontSize: '0.74rem', color: 'var(--text-muted)', fontWeight: 600 }}>
              (All Profile G. Owners • All Months • Invoice vs Payments &amp; Running Balance)
            </span>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
            {/* All / Pending Balance Filter Dropdown */}
            <div style={{
              display: 'inline-flex',
              alignItems: 'center',
              gap: '7px',
              background: 'var(--bg-base)',
              border: '1.5px solid var(--border-medium, var(--border-subtle))',
              borderRadius: '7px',
              padding: '0 10px',
              height: '38px',
              boxSizing: 'border-box'
            }}>
              <span style={{
                fontSize: '0.74rem',
                fontWeight: 800,
                color: 'var(--text-muted)',
                textTransform: 'uppercase',
                letterSpacing: '0.04em',
                whiteSpace: 'nowrap'
              }}>
                Balance:
              </span>
              <select
                value={reportBalanceFilter}
                onChange={e => setReportBalanceFilter(e.target.value as 'all' | 'pending')}
                title="Filter Report by All balances or Pending (non-zero) balances"
                style={{
                  border: 'none',
                  outline: 'none',
                  background: 'transparent',
                  color: reportBalanceFilter === 'pending' ? '#b45309' : 'var(--text-primary)',
                  fontSize: '0.86rem',
                  fontWeight: 800,
                  cursor: 'pointer',
                  paddingRight: '4px'
                }}
              >
                <option value="all">All</option>
                <option value="pending">Pending Balance</option>
              </select>
            </div>

            {/* Total Invoice KPI Badge (Excel Sheet View style) */}
            <div style={{
              display: 'inline-flex',
              alignItems: 'center',
              gap: '0.5rem',
              background: 'linear-gradient(135deg, rgba(37, 99, 235, 0.14) 0%, rgba(79, 70, 229, 0.10) 100%)',
              border: '2px solid #2563eb',
              padding: '3px 12px',
              borderRadius: '7px',
              boxShadow: '0 2px 8px rgba(37, 99, 235, 0.16)',
              height: '38px',
              boxSizing: 'border-box'
            }}>
              <span style={{
                fontSize: '0.74rem',
                fontWeight: 900,
                color: 'var(--text-main, var(--text-primary))',
                textTransform: 'uppercase',
                letterSpacing: '0.05em',
                whiteSpace: 'nowrap'
              }}>
                TOTAL INVOICE:
              </span>
              <span style={{
                fontSize: '1.25rem',
                fontWeight: 900,
                color: '#2563eb',
                fontFamily: 'var(--font-mono)',
                letterSpacing: '-0.02em',
                textShadow: '0 1px 2px rgba(37, 99, 235, 0.18)'
              }}>
                {formatMoney(totalReportInvoice)}
              </span>
            </div>

            {/* Paid KPI Badge (Excel Sheet View style, Dark Green) */}
            <div style={{
              display: 'inline-flex',
              alignItems: 'center',
              gap: '0.5rem',
              background: 'linear-gradient(135deg, rgba(6, 95, 70, 0.15) 0%, rgba(16, 185, 129, 0.10) 100%)',
              border: '2px solid #047857',
              padding: '3px 12px',
              borderRadius: '7px',
              boxShadow: '0 2px 8px rgba(4, 120, 87, 0.18)',
              height: '38px',
              boxSizing: 'border-box'
            }}>
              <span style={{
                fontSize: '0.74rem',
                fontWeight: 900,
                color: 'var(--text-main, var(--text-primary))',
                textTransform: 'uppercase',
                letterSpacing: '0.05em',
                whiteSpace: 'nowrap'
              }}>
                PAID:
              </span>
              <span style={{
                fontSize: '1.25rem',
                fontWeight: 900,
                color: '#065f46',
                fontFamily: 'var(--font-mono)',
                letterSpacing: '-0.02em',
                textShadow: '0 1px 2px rgba(6, 95, 70, 0.18)'
              }}>
                {formatMoney(totalReportPayment)}
              </span>
            </div>

            {/* Balance KPI Badge (Excel Sheet View style) */}
            <div style={{
              display: 'inline-flex',
              alignItems: 'center',
              gap: '0.5rem',
              background: totalReportBalance < 0
                ? 'rgba(220, 38, 38, 0.10)'
                : totalReportBalance === 0
                  ? 'rgba(6, 95, 70, 0.12)'
                  : 'rgba(217, 119, 6, 0.12)',
              border: `2px solid ${totalReportBalance < 0 ? '#dc2626' : totalReportBalance === 0 ? '#047857' : '#d97706'}`,
              padding: '3px 12px',
              borderRadius: '7px',
              boxShadow: '0 2px 8px rgba(0, 0, 0, 0.08)',
              height: '38px',
              boxSizing: 'border-box'
            }}>
              <span style={{
                fontSize: '0.74rem',
                fontWeight: 900,
                color: 'var(--text-main, var(--text-primary))',
                textTransform: 'uppercase',
                letterSpacing: '0.05em',
                whiteSpace: 'nowrap'
              }}>
                BALANCE:
              </span>
              <span style={{
                fontSize: '1.25rem',
                fontWeight: 900,
                color: totalReportBalance < 0 ? '#dc2626' : totalReportBalance === 0 ? '#065f46' : '#b45309',
                fontFamily: 'var(--font-mono)',
                letterSpacing: '-0.02em'
              }}>
                {totalReportBalance < 0 ? `-${formatMoney(Math.abs(totalReportBalance))}` : formatMoney(totalReportBalance)}
              </span>
            </div>
          </div>
        </div>

        {/* Report Table Body */}
        <div style={{ flex: 1, minHeight: 0, overflow: 'auto' }}>
          {reportLoading && reportRows.length === 0 ? (
            <div style={{ padding: '1.25rem', textAlign: 'center', fontSize: '0.8rem', color: 'var(--text-muted)' }}>
              Loading report...
            </div>
          ) : filteredReportRows.length === 0 ? (
            <div style={{ padding: '1.5rem', textAlign: 'center', fontSize: '0.8rem', color: 'var(--text-muted)', fontWeight: 600 }}>
              {reportBalanceFilter === 'pending'
                ? 'No pending balance records found (all balances settled).'
                : 'No profile invoice or payment records found.'}
            </div>
          ) : (
            <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: '0.88rem', textAlign: 'left' }}>
              <thead style={{
                position: 'sticky',
                top: 0,
                zIndex: 2,
                background: 'var(--bg-surface-elevated, var(--bg-surface))',
                borderBottom: '2px solid var(--border-subtle)'
              }}>
                <tr style={{ height: '36px', color: 'var(--text-muted)', fontSize: '0.74rem', textTransform: 'uppercase', letterSpacing: '0.03em' }}>
                  <th style={{ padding: '6px 12px', minWidth: '190px' }}>Profile G. Owner</th>
                  <th style={{ padding: '6px 12px', width: '175px' }}>Activity Code</th>
                  <th style={{ padding: '6px 12px', width: '105px', textAlign: 'center' }}>Month</th>
                  <th style={{ padding: '6px 12px', width: '190px', textAlign: 'right' }}>Invoice Amount</th>
                  <th style={{ padding: '6px 12px', width: '190px', textAlign: 'right' }}>Payment</th>
                  <th style={{ padding: '6px 12px', width: '190px', textAlign: 'right' }}>Balance</th>
                </tr>
              </thead>
              <tbody>
                {filteredReportRows.map((rr, idx) => {
                  const balColor = rr.balance < 0 ? '#dc2626' : rr.balance === 0 ? '#065f46' : '#b45309';
                  const topBorder = rr.showOwnerName && idx > 0
                    ? '2px solid var(--border-medium, var(--border-subtle))'
                    : '1px solid var(--border-subtle)';

                  return (
                    <tr
                      key={`rep_${rr.prfgrpOwnCode}_${rr.monthYear}_${rr.paymentCode}_${idx}`}
                      style={{
                        height: '44px',
                        borderTop: topBorder,
                        background: idx % 2 === 0 ? 'transparent' : 'rgba(0, 0, 0, 0.015)'
                      }}
                    >
                      {/* Profile G. Owner */}
                      <td style={{ padding: '5px 12px', fontWeight: 800, color: 'var(--text-primary)', fontSize: '0.86rem' }}>
                        {rr.showOwnerName ? (
                          <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                            <span>{rr.groupOwnerName}</span>
                            <span style={{
                              fontSize: '0.66rem',
                              padding: '1px 5px',
                              borderRadius: '3px',
                              background: 'rgba(79, 70, 229, 0.1)',
                              color: '#4f46e5',
                              fontFamily: 'var(--font-mono)',
                              fontWeight: 700
                            }}>
                              #{rr.prfgrpOwnCode}
                            </span>
                          </div>
                        ) : ''}
                      </td>

                      {/* Activity Code (placed BEFORE Month; empty when no payment) */}
                      <td style={{ padding: '5px 12px' }}>
                        {rr.activityCode ? (
                          <button
                            type="button"
                            onClick={() => handleRetrieveByActivityCode(rr.activityCode)}
                            title="Click to retrieve this payment into the top table"
                            style={{
                              display: 'inline-block',
                              padding: '2px 8px',
                              borderRadius: '4px',
                              border: '1px solid rgba(79, 70, 229, 0.25)',
                              background: 'rgba(79, 70, 229, 0.09)',
                              color: '#4f46e5',
                              fontFamily: 'var(--font-mono)',
                              fontWeight: 800,
                              fontSize: '0.76rem',
                              cursor: 'pointer',
                              whiteSpace: 'nowrap'
                            }}
                          >
                            {rr.activityCode}
                          </button>
                        ) : ''}
                      </td>

                      {/* Month */}
                      <td style={{ padding: '5px 12px', textAlign: 'center' }}>
                        <span style={{
                          display: 'inline-block',
                          padding: '2px 8px',
                          borderRadius: '4px',
                          background: 'rgba(59, 130, 246, 0.1)',
                          color: '#2563eb',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 800,
                          fontSize: '0.76rem'
                        }}>
                          {rr.monthYear}
                        </span>
                      </td>

                      {/* Invoice Amount (Excel-Sheet-View scale & bold) */}
                      <td style={{
                        padding: '6px 12px',
                        textAlign: 'right',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 900,
                        fontSize: '1.18rem',
                        letterSpacing: '-0.02em',
                        color: 'var(--text-primary)'
                      }}>
                        {rr.invoiceAmount != null ? formatMoney(rr.invoiceAmount) : ''}
                      </td>

                      {/* Payment (Excel-Sheet-View scale, bold dark green) */}
                      <td
                        title={rr.paymentCode > 0 ? `${rr.paymentDate}${rr.detail ? ` — ${rr.detail}` : ''}` : 'No payment recorded'}
                        style={{
                          padding: '6px 12px',
                          textAlign: 'right',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 900,
                          fontSize: '1.18rem',
                          letterSpacing: '-0.02em',
                          color: rr.paymentAmount > 0 ? '#065f46' : 'var(--text-muted)'
                        }}
                      >
                        {formatMoney(rr.paymentAmount)}
                      </td>

                      {/* Balance (Excel-Sheet-View scale & bold) */}
                      <td style={{
                        padding: '6px 12px',
                        textAlign: 'right',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 900,
                        fontSize: '1.2rem',
                        letterSpacing: '-0.02em',
                        color: balColor
                      }}>
                        {rr.balance < 0 ? `-${formatMoney(Math.abs(rr.balance))}` : formatMoney(rr.balance)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}
        </div>
      </div>
    </div>
  );
};
