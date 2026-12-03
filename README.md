<div align="center">

# 🧾 Rizviz Invoicing — Financial Suite

**Enterprise PowerBuilder-to-Modern-Web Financial, Billing & Collections Platform**

[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![React](https://img.shields.io/badge/React-19-61DAFB?style=for-the-badge&logo=react&logoColor=black)](https://react.dev/)
[![TypeScript](https://img.shields.io/badge/TypeScript-6-3178C6?style=for-the-badge&logo=typescript&logoColor=white)](https://www.typescriptlang.org/)
[![Vite](https://img.shields.io/badge/Vite-8-646CFF?style=for-the-badge&logo=vite&logoColor=white)](https://vite.dev/)
[![SQL Server](https://img.shields.io/badge/SQL_Server-Accounting_System-CC2927?style=for-the-badge&logo=microsoftsqlserver&logoColor=white)](https://www.microsoft.com/sql-server)
[![Docker](https://img.shields.io/badge/Docker-Caddy_HTTPS-2496ED?style=for-the-badge&logo=docker&logoColor=white)](https://www.docker.com/)

<br />

<img src="docs/images/executive-dashboard.jpg" alt="Rizviz Invoicing Executive Dashboard" width="100%" />

</div>

---

## ✨ Overview

**Rizviz Invoicing Financial Suite** is a full-stack enterprise financial platform migrating legacy PowerBuilder billing workflows into a fast, responsive **.NET 8 Web API** + **React / TypeScript** suite backed by **Microsoft SQL Server (`Accounting_System`)**.

It brings spreadsheet-speed profile invoicing, prorated project billing calculations, multi-vendor company invoicing, advance deductions, automated **Excel (`ClosedXML`)** & **PDF (`QuestPDF`)** generation, **SMTP (`MailKit`)** invoice dispatching with send-tracking, and full payment collections with running balances under one unified interface.

---

## 🚀 Core Modules & Features

| Module | What It Does |
| :--- | :--- |
| **📊 Executive Dashboard** | Real-time financial KPIs (`Total Billed USD`, `Total Income PKR`, `Active Invoices`, `Latest Billing Cycle`), top invoiced vendors breakdown, billing cycle history, and recent invoice feed with Dark/Light theme support. |
| **🏢 Company Invoices** | Manage and review company-level invoiced line items across vendors (e.g., Silmun, Paid epx) with multi-currency (PKR / USD) exchange rate visibility and Branch 5 foreign flags. |
| **💸 Advance Funds** | Track and apply resource advance deductions prior to final settlement. |
| **📄 Final Invoice & PDF** | Generate final consolidated statements and download print-ready PDF invoices powered by **QuestPDF**. |
| **👥 Profile Invoicing Workspace** | Complete multi-tab billing & collections cockpit with per-tab owner filter isolation: |
| ├─ **Excel Sheet View** | High-density spreadsheet grid with prorated project charges, `Total Cost`, `Total Actual`, `Total Other`, prominent **`TOTAL INVOICE`** calculation (`Total Actual + Total Other`), foreign branch highlighting, and fresh recalculation + transactional posting. |
| ├─ **Unprocessed** | Fast two-query batched identification of pending Profile Group Owners synced 1:1 with Excel Sheet View totals. |
| ├─ **To Be Discussed** | Dedicated staging queue for invoices requiring review before finalization, with double-click navigation straight into the sheet. |
| ├─ **Processed & Email** | Email-aware sorting (unsent owners surfaced first), custom `To / Cc / Bcc / Reply-To / Subject`, optional Total Cost & Total Invoice columns, **MailKit** SMTP dispatch, and **ClosedXML** Excel attachments named dynamically per owner & billing month. |
| ├─ **Change Summary** | Full audit trail of invoice adjustments with row highlighting and one-click sheet inspection. |
| ├─ **Total Invoices** | Persistent monthly snapshot ledger (`dbo.profile_total_invoices`) with `Processed / Unprocessed / All` status filtering and net margin KPIs. |
| └─ **Payments & Collections** | Split-screen collection ledger (`dbo.Profile_payment_invoices`) featuring **`COL-<Owner>-<Month>-<Seq>`** activity codes, `Edit` lock protection, live runtime Amount summation above the column header, spinner-free dark-green numeric entry, instant Activity Code retrieval, and an all-owners / all-months **Running Balance Report**. |
| **🗂️ Lookups & Master Data** | Centralized management of vendors (`setups.vendors`), profile group owners (`prof.Profile_Owners`), rates, and lookup tables. |

---

## 🏗️ Architecture & Project Structure

Clean Architecture backend (`Domain → Application → Infrastructure → Api`) paired with a modular React + Vite frontend:

```text
RizvizInvoicing/
├── backend/
│   ├── publish/                         # Published .NET 8 Release binaries for Docker image
│   └── src/
│       ├── RizvizInvoicing.Domain/          # Core entities & business models
│       ├── RizvizInvoicing.Application/     # Service contracts & DTOs
│       ├── RizvizInvoicing.Infrastructure/  # SQL Server (EF Core + ADO.NET), ClosedXML, QuestPDF, MailKit SMTP
│       └── RizvizInvoicing.Api/             # REST Controllers, JWT Auth, Swagger/OpenAPI, Serilog
├── frontend/
│   └── src/
│       ├── api/                         # Typed API client with JWT handling
│       ├── components/                  # Dashboard, Excel Sheet View, Email, Payments, Total Invoices, Lookups
│       ├── context/                     # Global month & authentication context
│       ├── types/                       # Shared TypeScript interfaces
│       └── utils/                       # Currency/date formatting helpers
├── docs/
│   └── images/                          # Documentation screenshots
├── Dockerfile                           # .NET 8 ASP.NET runtime container
└── docker-compose.yml                   # Backend container + Caddy automatic HTTPS reverse proxy
```

---

## 🛠️ Tech Stack

| Layer | Technologies |
| :--- | :--- |
| **Frontend** | React 19, TypeScript, Vite 8, Lucide React, CSS Custom Properties (Light & Dark themes) |
| **Backend API** | .NET 8 (ASP.NET Core Web API), JWT Bearer Authentication, Swagger / OpenAPI, Serilog |
| **Data & Persistence** | Microsoft SQL Server (`Accounting_System`), Entity Framework Core 8, `IMemoryCache` |
| **Documents & Email** | ClosedXML (`0.105.1`) for Excel exports, QuestPDF (`2024.10.2`) for PDF generation, MailKit (`4.18.2`) for SMTP |
| **Security & Auth** | BCrypt.Net password hashing, JWT tokens, ASP.NET Data Protection |
| **Infrastructure** | Vercel (Frontend CDN), AWS EC2 (`t3.small`) + Docker + Caddy (Automated Let's Encrypt HTTPS) |

---

## ⚡ Getting Started (Local Development)

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Node.js 20+](https://nodejs.org/)
- Access to the SQL Server database (`Accounting_System`)

### 1. Configure Environment
Copy `.env.example` to `.env` in the repository root and fill in your SQL Server connection string, JWT secret (32+ bytes), and SMTP settings.

### 2. Run the Backend API
```bash
cd backend/src/RizvizInvoicing.Api
dotnet run
```
Swagger UI is available in development mode for interactive API exploration.

### 3. Run the Frontend
```bash
cd frontend
npm install
npm run dev
```
Open **`http://localhost:5173`** in your browser.

---

## 🚢 Production Deployment

### Frontend (Vercel)
Connected directly to the `main` branch (`frontend/`), configured via `frontend/.env.production` to communicate over HTTPS with the API reverse proxy. Every push to `main` triggers an automatic Vercel production build (`tsc -b && vite build`).

### Backend (Docker + Caddy on AWS EC2)
Publish release binaries before pushing updates, then pull and rebuild the backend container on EC2:

```bash
# Locally: publish .NET 8 Release binaries & push
dotnet publish backend/src/RizvizInvoicing.Api/RizvizInvoicing.Api.csproj -c Release -o backend/publish

# On EC2: pull latest main and restart backend container
cd ~/Invoicing-Module && git pull origin main && sudo docker compose up -d --build backend
```

---

<div align="center">

Made with ❤️ by **Qamer Hassan**

</div>
