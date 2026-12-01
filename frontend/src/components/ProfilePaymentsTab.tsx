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
  Lock
} from 'lucide-react';
import { api } from '../api/client';
import type {
  ProfileGroupOwnerDto,
  ProfilePaymentInvoiceDto,
  ProfilePaymentReportRowDto,
  VendorDto
} from '../types';
import { OwnerSearchSelect } from './OwnerSearchSelect';
import { LoadingIndicator } from './LoadingIndicator';
import { formatMoney } from '../utils/format';

interface Props {
  groupOwners?: ProfileGroupOwnerDto[];
  initialMonth?: string;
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

export const ProfilePaymentsTab: React.FC<Props> = ({
  groupOwners = [],
  initialMonth = ''
}) => {
  const [month, setMonth] = useState((initialMonth || '').trim().replace('-', '').toUpperCase());
  const [ownerCode, setOwnerCode] = useState<number | ''>('');
  const [ownersList, setOwnersList] = useState<ProfileGroupOwnerDto[]>(groupOwners);
  const [vendors, setVendors] = useState<VendorDto[]>([]);
  const [rows, setRows] = useState<PaymentGridRow[]>([]);
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [isEditMode, setIsEditMode] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [successMsg, setSuccessMsg] = useState<string | null>(null);

  // Bottom Report state (read-only)
  const [reportRows, setReportRows] = useState<ProfilePaymentReportRowDto[]>([]);
  const [reportLoading, setReportLoading] = useState(false);
  const [reportAllMonths, setReportAllMonths] = useState(true);

  useEffect(() => {
    if (groupOwners && groupOwners.length > 0) {
      setOwnersList(groupOwners);
    }
  }, [groupOwners]);

  useEffect(() => {
    if (initialMonth) {
      const cleaned = initialMonth.trim().replace('-', '').toUpperCase();
      if (cleaned && cleaned !== month) {
        setMonth(cleaned);
      }
    }
  }, [initialMonth]);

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

  const flashSuccess = (msg: string) => {
    setSuccessMsg(msg);
    setTimeout(() => setSuccessMsg(null), 4500);
  };

  const mapDtoToRow = (dto: ProfilePaymentInvoiceDto): PaymentGridRow => ({
    localId: `saved_${dto.paymentCode}`,
    paymentCode: dto.paymentCode,
    prfgrpOwnCode: dto.prfgrpOwnCode,
    groupOwnerName: dto.groupOwnerName || `Owner #${dto.prfgrpOwnCode}`,
    activityCode: dto.activityCode || `INV-${dto.prfgrpOwnCode}-${dto.monthYear}`,
    paymentDate: dto.paymentDate || getTodayIso(),
    monthYear: (dto.monthYear || '').trim().toUpperCase(),
    detail: dto.detail || '',
    paymentAmt: dto.paymentAmt != null ? String(dto.paymentAmt) : '0',
    vendCode: dto.vendCode ?? '',
    isNew: false,
    isDirty: false
  });

  const load = useCallback(async () => {
    setLoading(true);
    setError(null);
    const cleanMonth = month ? month.trim().replace('-', '').toUpperCase() : '';
    const selectedOwner = ownerCode !== '' ? Number(ownerCode) : undefined;
    try {
      const data = await api.getProfilePaymentInvoices(cleanMonth || undefined, selectedOwner);
      const savedGridRows = (Array.isArray(data) ? data : []).map(mapDtoToRow);
      // Preserve any unsaved draft rows still in progress for this session
      setRows(prev => {
        const unsavedDrafts = prev.filter(r => r.isNew);
        return [...unsavedDrafts, ...savedGridRows];
      });
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to load payment records.');
    } finally {
      setLoading(false);
    }
  }, [month, ownerCode]);

  const loadReport = useCallback(async () => {
    setReportLoading(true);
    const cleanMonth = month ? month.trim().replace('-', '').toUpperCase() : '';
    const selectedOwner = ownerCode !== '' ? Number(ownerCode) : undefined;
    try {
      const data = await api.getProfilePaymentReport(
        reportAllMonths ? undefined : (cleanMonth || undefined),
        selectedOwner
      );
      setReportRows(Array.isArray(data) ? data : []);
    } catch (e) {
      console.warn('Failed to load payment report:', e);
    } finally {
      setReportLoading(false);
    }
  }, [month, ownerCode, reportAllMonths]);

  useEffect(() => {
    load();
  }, [load]);

  useEffect(() => {
    loadReport();
  }, [loadReport]);

  const handleAddPayment = () => {
    setError(null);
    if (ownerCode === '' || Number(ownerCode) <= 0) {
      setError('Please select a Profile G. Owner first before clicking + Add Payment.');
      return;
    }

    const codeNum = Number(ownerCode);
    const matchedOwner = ownersList.find(o => o.prfOwnCode === codeNum);
    const ownerName = matchedOwner?.profileName?.trim() || `Owner #${codeNum}`;
    const cleanMonth = (month || '').trim().replace('-', '').toUpperCase();
    const defaultVendCode = vendors.length > 0 ? vendors[0].vendCode : '';

    const newRow: PaymentGridRow = {
      localId: `new_${Date.now()}_${Math.random().toString(36).slice(2, 7)}`,
      paymentCode: null,
      prfgrpOwnCode: codeNum,
      groupOwnerName: ownerName,
      activityCode: cleanMonth ? `INV-${codeNum}-${cleanMonth}` : `INV-${codeNum}-`,
      paymentDate: getTodayIso(),
      monthYear: cleanMonth,
      detail: '',
      paymentAmt: '',
      vendCode: defaultVendCode,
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
          updated.activityCode = `INV-${updated.prfgrpOwnCode}-${cm}`;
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
    if (!window.confirm(`Delete saved payment #${row.paymentCode} (${row.groupOwnerName}, ${formatMoney(Number(row.paymentAmt) || 0)})?`)) {
      return;
    }
    setError(null);
    try {
      await api.deleteProfilePaymentInvoice(row.paymentCode);
      setRows(prev => prev.filter(r => r.localId !== row.localId));
      await loadReport();
      flashSuccess(`Payment #${row.paymentCode} deleted.`);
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
        setError(`Month Year is required for ${r.groupOwnerName}.`);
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

      // Clear draft rows, lock edit mode back, and refresh both saved table & bottom report
      setRows(prev => prev.filter(r => !r.isNew));
      setIsEditMode(false);
      await Promise.all([load(), loadReport()]);
      flashSuccess(res.message || `${res.savedCount} payment(s) saved successfully!`);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Failed to save payment records.');
    } finally {
      setSaving(false);
    }
  };

  const totalPaymentsAmt = useMemo(() => {
    return rows.reduce((sum, r) => sum + (parseFloat(r.paymentAmt) || 0), 0);
  }, [rows]);

  return (
    <div style={{ flex: 1, minHeight: 0, padding: '4px', display: 'flex', flexDirection: 'column', gap: '6px', overflow: 'hidden' }}>
      {/* ── Top Toolbar: Profile G. Owner DDDW + Month + Refresh on Left | + Add Payment & Save on Right ── */}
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
        <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
          {/* Profile G. Owner DDDW (same as other tabs) */}
          <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
            <span style={{ fontSize: '0.78rem', color: 'var(--text-primary)', fontWeight: 800, whiteSpace: 'nowrap' }}>
              Profile G. Owner:
            </span>
            <div style={{ width: '230px' }}>
              <OwnerSearchSelect
                owners={ownersList}
                value={ownerCode}
                onChange={(val) => {
                  setOwnerCode(val);
                  setError(null);
                }}
                allowAll={true}
                placeholder="All Owners (Select to Add)"
                emptyMessage="No profile group owners found"
                compact={true}
              />
            </div>
          </div>

          {/* Month Input */}
          <div style={{ display: 'flex', alignItems: 'center', gap: '4px' }}>
            <span style={{ fontSize: '0.74rem', color: 'var(--text-muted)', fontWeight: 700 }}>Month:</span>
            <input
              type="text"
              value={month}
              onChange={e => setMonth(e.target.value.toUpperCase())}
              placeholder="NOV26"
              maxLength={7}
              style={{
                padding: '2px 6px',
                borderRadius: '4px',
                border: '1px solid var(--border-subtle)',
                background: 'var(--bg-base)',
                color: 'var(--text-primary)',
                fontSize: '0.78rem',
                fontFamily: 'var(--font-mono)',
                width: '78px',
                height: '28px',
                boxSizing: 'border-box'
              }}
            />
          </div>

          <button
            type="button"
            onClick={() => { load(); loadReport(); }}
            disabled={loading || saving}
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
          >
            <RefreshCw size={13} className={loading ? 'animate-spin' : ''} />
            <span>Refresh</span>
          </button>

          {/* Quick summary badge */}
          <div style={{
            display: 'inline-flex',
            alignItems: 'center',
            gap: '6px',
            padding: '3px 10px',
            borderRadius: '6px',
            background: 'rgba(16, 185, 129, 0.1)',
            border: '1px solid rgba(16, 185, 129, 0.28)',
            fontSize: '0.78rem',
            fontWeight: 800,
            color: '#10b981'
          }}>
            <span>Rows: {rows.length}</span>
            <span style={{ opacity: 0.4 }}>|</span>
            <span>Total: {formatMoney(totalPaymentsAmt)}</span>
          </div>
        </div>

        {/* Right Side: Edit toggle (left of Add Payment) + Add Payment & Save buttons */}
        <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
          <button
            type="button"
            onClick={async () => {
              if (isEditMode && rows.some(r => !r.isNew && r.isDirty)) {
                if (!window.confirm('Discard unsaved edits to existing payment rows and lock them again?')) {
                  return;
                }
                setIsEditMode(false);
                await load();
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
            title={isEditMode ? 'Saved rows unlocked for editing — click to lock again' : 'Saved rows are frozen — click Edit to unlock existing rows'}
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

      {/* ── Payments Entry & List Table (Top 50%) ── */}
      <div style={{
        flex: '1 1 0',
        minHeight: 0,
        background: 'var(--bg-surface)',
        border: '1px solid var(--border-subtle)',
        borderRadius: 'var(--radius-md, 6px)',
        overflow: 'auto',
        position: 'relative'
      }}>
        {loading && rows.length === 0 ? (
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%' }}>
            <LoadingIndicator message="Loading payments from dbo.Profile_payment_invoices..." />
          </div>
        ) : rows.length === 0 ? (
          <div style={{
            display: 'flex',
            flexDirection: 'column',
            alignItems: 'center',
            justifyContent: 'center',
            height: '100%',
            color: 'var(--text-muted)',
            gap: '8px',
            padding: '2rem'
          }}>
            <CreditCard size={34} style={{ opacity: 0.35 }} />
            <div style={{ fontSize: '0.88rem', fontWeight: 700 }}>
              No payment entries found
            </div>
            <div style={{ fontSize: '0.76rem', textAlign: 'center' }}>
              Select a <b>Profile G. Owner</b> above and click <b>+ Add Payment</b> to insert a payment row.
            </div>
          </div>
        ) : (
          <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: '0.83rem', textAlign: 'left' }}>
            <thead style={{
              position: 'sticky',
              top: 0,
              zIndex: 2,
              background: 'var(--bg-surface-elevated, var(--bg-surface))',
              borderBottom: '2px solid var(--border-subtle)'
            }}>
              <tr style={{ height: '36px', color: 'var(--text-muted)', fontSize: '0.72rem', textTransform: 'uppercase', letterSpacing: '0.03em' }}>
                <th style={{ padding: '6px 10px', width: '60px', textAlign: 'center' }}>Pay #</th>
                <th style={{ padding: '6px 10px', minWidth: '180px' }}>PO (Profile Owner)</th>
                <th style={{ padding: '6px 10px', width: '140px' }}>Activity Code</th>
                <th style={{ padding: '6px 10px', width: '135px' }}>Date</th>
                <th style={{ padding: '6px 10px', width: '95px' }}>Mnth Year</th>
                <th style={{ padding: '6px 10px', minWidth: '220px' }}>Details</th>
                <th style={{ padding: '6px 10px', width: '135px', textAlign: 'right' }}>Amount</th>
                <th style={{ padding: '6px 10px', width: '185px' }}>Received By</th>
                <th style={{ padding: '6px 10px', width: '60px', textAlign: 'center' }}>Action</th>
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
                      height: '44px',
                      borderBottom: '1px solid var(--border-subtle)',
                      background: rowBg
                    }}
                  >
                    {/* Payment Code */}
                    <td style={{ padding: '5px 8px', textAlign: 'center', fontFamily: 'var(--font-mono)', fontSize: '0.75rem', fontWeight: 700, color: r.isNew ? '#4f46e5' : 'var(--text-muted)' }}>
                      {r.paymentCode ? `#${r.paymentCode}` : 'NEW'}
                    </td>

                    {/* PO: Profile Owner Name */}
                    <td style={{ padding: '5px 10px' }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                        <span style={{ fontWeight: 800, color: 'var(--text-primary)', fontSize: '0.84rem' }}>
                          {r.groupOwnerName}
                        </span>
                        <span style={{
                          fontSize: '0.68rem',
                          padding: '1px 5px',
                          borderRadius: '3px',
                          background: 'rgba(79, 70, 229, 0.1)',
                          color: '#4f46e5',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 700
                        }}>
                          #{r.prfgrpOwnCode}
                        </span>
                      </div>
                    </td>

                    {/* Activity Code (Auto-generated INV-<ownerCode>-<monthYear>) */}
                    <td style={{ padding: '5px 10px' }}>
                      <span style={{
                        display: 'inline-block',
                        padding: '2px 8px',
                        borderRadius: '4px',
                        background: r.isNew ? 'rgba(99, 102, 241, 0.12)' : 'rgba(59, 130, 246, 0.1)',
                        color: r.isNew ? '#4f46e5' : '#2563eb',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 800,
                        fontSize: '0.76rem',
                        whiteSpace: 'nowrap'
                      }}
                        title={r.isNew ? 'Auto-generated on Save' : 'Saved Activity Code'}
                      >
                        {r.activityCode}
                      </span>
                    </td>

                    {/* Date */}
                    <td style={{ padding: '4px 8px' }}>
                      <input
                        type="date"
                        value={r.paymentDate}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'paymentDate', e.target.value)}
                        style={{
                          width: '100%',
                          height: '28px',
                          padding: '2px 6px',
                          borderRadius: '4px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.78rem',
                          fontFamily: 'var(--font-mono)',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.9 : 1
                        }}
                      />
                    </td>

                    {/* Mnth Year */}
                    <td style={{ padding: '4px 8px' }}>
                      <input
                        type="text"
                        value={r.monthYear}
                        maxLength={7}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'monthYear', e.target.value)}
                        placeholder="NOV26"
                        style={{
                          width: '100%',
                          height: '28px',
                          padding: '2px 6px',
                          borderRadius: '4px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.78rem',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 700,
                          textTransform: 'uppercase',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.9 : 1
                        }}
                      />
                    </td>

                    {/* Details */}
                    <td style={{ padding: '4px 8px' }}>
                      <input
                        type="text"
                        value={r.detail}
                        maxLength={300}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'detail', e.target.value)}
                        placeholder={isLocked ? '' : 'Enter payment details...'}
                        style={{
                          width: '100%',
                          height: '28px',
                          padding: '2px 8px',
                          borderRadius: '4px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.80rem',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.9 : 1
                        }}
                      />
                    </td>

                    {/* Amount */}
                    <td style={{ padding: '4px 8px' }}>
                      <input
                        type="number"
                        step="0.01"
                        min="0"
                        value={r.paymentAmt}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'paymentAmt', e.target.value)}
                        placeholder="0.00"
                        style={{
                          width: '100%',
                          height: '28px',
                          padding: '2px 8px',
                          borderRadius: '4px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: '#10b981',
                          fontSize: '0.86rem',
                          fontWeight: 800,
                          fontFamily: 'var(--font-mono)',
                          textAlign: 'right',
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'text',
                          opacity: isLocked ? 0.95 : 1
                        }}
                      />
                    </td>

                    {/* Received By (vend_code DDDW from setups.vendors) */}
                    <td style={{ padding: '4px 8px' }}>
                      <select
                        value={r.vendCode}
                        disabled={isLocked}
                        onChange={e => updateRowField(r.localId, 'vendCode', e.target.value ? Number(e.target.value) : '')}
                        style={{
                          width: '100%',
                          height: '28px',
                          padding: '2px 6px',
                          borderRadius: '4px',
                          border: isLocked ? '1px solid transparent' : '1px solid var(--border-subtle)',
                          background: inputBg,
                          color: 'var(--text-primary)',
                          fontSize: '0.78rem',
                          fontWeight: 600,
                          boxSizing: 'border-box',
                          cursor: isLocked ? 'default' : 'pointer',
                          opacity: isLocked ? 0.9 : 1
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
                    <td style={{ padding: '4px 8px', textAlign: 'center' }}>
                      <button
                        type="button"
                        onClick={() => handleRemoveOrDelete(r)}
                        disabled={isLocked}
                        title={isLocked ? 'Click Edit above to unlock & delete' : r.isNew ? 'Remove draft row' : 'Delete saved payment'}
                        style={{
                          background: isLocked ? 'transparent' : 'rgba(239, 68, 68, 0.08)',
                          border: isLocked ? '1px solid transparent' : '1px solid rgba(239, 68, 68, 0.25)',
                          color: isLocked ? 'var(--text-muted)' : '#ef4444',
                          borderRadius: '4px',
                          padding: '4px 6px',
                          cursor: isLocked ? 'not-allowed' : 'pointer',
                          opacity: isLocked ? 0.35 : 1,
                          display: 'inline-flex',
                          alignItems: 'center',
                          justifyContent: 'center'
                        }}
                      >
                        <Trash2 size={13} />
                      </button>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>

      {/* ── Bottom Read-Only Payment Balance Report (Bottom 50%, per paper design) ── */}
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
          padding: '6px 12px',
          background: 'var(--bg-surface-elevated, var(--bg-secondary))',
          borderBottom: '1px solid var(--border-subtle)',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: '8px',
          flexShrink: 0
        }}>
          <div style={{ display: 'flex', alignItems: 'center', gap: '7px' }}>
            <FileBarChart2 size={15} color="#4f46e5" />
            <span style={{ fontSize: '0.84rem', fontWeight: 800, color: 'var(--text-primary)' }}>
              Report
            </span>
            <span style={{ fontSize: '0.72rem', color: 'var(--text-muted)', fontWeight: 600 }}>
              (Profile G. Owner • Month • Invoice Amount vs Payments • Running Balance)
            </span>
          </div>

          <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
            {month.trim() && (
              <div style={{
                display: 'inline-flex',
                borderRadius: '5px',
                border: '1px solid var(--border-subtle)',
                overflow: 'hidden',
                fontSize: '0.72rem',
                fontWeight: 700
              }}>
                <button
                  type="button"
                  onClick={() => setReportAllMonths(true)}
                  style={{
                    padding: '2px 8px',
                    border: 'none',
                    background: reportAllMonths ? '#4f46e5' : 'var(--bg-base)',
                    color: reportAllMonths ? '#ffffff' : 'var(--text-muted)',
                    cursor: 'pointer'
                  }}
                >
                  All Months
                </button>
                <button
                  type="button"
                  onClick={() => setReportAllMonths(false)}
                  style={{
                    padding: '2px 8px',
                    border: 'none',
                    borderLeft: '1px solid var(--border-subtle)',
                    background: !reportAllMonths ? '#4f46e5' : 'var(--bg-base)',
                    color: !reportAllMonths ? '#ffffff' : 'var(--text-muted)',
                    cursor: 'pointer'
                  }}
                >
                  Only {month.trim().replace('-', '').toUpperCase()}
                </button>
              </div>
            )}
          </div>
        </div>

        {/* Report Table Body */}
        <div style={{ flex: 1, minHeight: 0, overflow: 'auto' }}>
          {reportLoading && reportRows.length === 0 ? (
            <div style={{ padding: '1.25rem', textAlign: 'center', fontSize: '0.78rem', color: 'var(--text-muted)' }}>
              Loading report...
            </div>
          ) : reportRows.length === 0 ? (
            <div style={{ padding: '1.5rem', textAlign: 'center', fontSize: '0.78rem', color: 'var(--text-muted)', fontWeight: 600 }}>
              No saved payments to display in report yet.
            </div>
          ) : (
            <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: '0.84rem', textAlign: 'left' }}>
              <thead style={{
                position: 'sticky',
                top: 0,
                zIndex: 2,
                background: 'var(--bg-surface-elevated, var(--bg-surface))',
                borderBottom: '2px solid var(--border-subtle)'
              }}>
                <tr style={{ height: '32px', color: 'var(--text-muted)', fontSize: '0.72rem', textTransform: 'uppercase', letterSpacing: '0.03em' }}>
                  <th style={{ padding: '5px 12px', minWidth: '200px' }}>Profile G. Owner</th>
                  <th style={{ padding: '5px 12px', width: '110px', textAlign: 'center' }}>Month</th>
                  <th style={{ padding: '5px 12px', width: '165px', textAlign: 'right' }}>Invoice Amount</th>
                  <th style={{ padding: '5px 12px', width: '165px', textAlign: 'right' }}>Payment</th>
                  <th style={{ padding: '5px 12px', width: '165px', textAlign: 'right' }}>Balance</th>
                </tr>
              </thead>
              <tbody>
                {reportRows.map((rr, idx) => {
                  const balColor = rr.balance < 0 ? '#ef4444' : rr.balance === 0 ? '#10b981' : '#d97706';
                  const topBorder = rr.showOwnerName && idx > 0
                    ? '2px solid var(--border-medium, var(--border-subtle))'
                    : '1px solid var(--border-subtle)';

                  return (
                    <tr
                      key={`rep_${rr.paymentCode}`}
                      style={{
                        height: '36px',
                        borderTop: topBorder,
                        background: idx % 2 === 0 ? 'transparent' : 'rgba(0, 0, 0, 0.015)'
                      }}
                    >
                      {/* Profile G. Owner (only shown on first row of that owner group, matching paper sketch) */}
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

                      {/* Invoice Amount (only shown on first payment row of that owner+month) */}
                      <td style={{
                        padding: '5px 12px',
                        textAlign: 'right',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 800,
                        fontSize: '0.92rem',
                        color: 'var(--text-primary)'
                      }}>
                        {rr.invoiceAmount != null ? formatMoney(rr.invoiceAmount) : ''}
                      </td>

                      {/* Payment */}
                      <td
                        title={`${rr.paymentDate}${rr.detail ? ` — ${rr.detail}` : ''}`}
                        style={{
                          padding: '5px 12px',
                          textAlign: 'right',
                          fontFamily: 'var(--font-mono)',
                          fontWeight: 800,
                          fontSize: '0.92rem',
                          color: '#10b981'
                        }}
                      >
                        {formatMoney(rr.paymentAmount)}
                      </td>

                      {/* Balance */}
                      <td style={{
                        padding: '5px 12px',
                        textAlign: 'right',
                        fontFamily: 'var(--font-mono)',
                        fontWeight: 900,
                        fontSize: '0.94rem',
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
