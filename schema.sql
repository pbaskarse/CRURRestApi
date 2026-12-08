PRAGMA journal_mode = WAL; -- Crucial: allows concurrent reads while background jobs write!

CREATE TABLE companies (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    symbol TEXT UNIQUE NOT NULL,
    isin TEXT UNIQUE NOT NULL,
    name TEXT NOT NULL,
    sector TEXT,
    industry TEXT,
    updated_at TEXT DEFAULT (datetime('now'))
);

CREATE TABLE company_ratios (
    company_id INTEGER PRIMARY KEY REFERENCES companies(id) ON DELETE CASCADE,
    current_price REAL,
    market_cap_cr REAL,
    pe_ratio REAL,
    pb_ratio REAL,
    roce_pct REAL,
    roe_pct REAL,
    debt_to_equity REAL,
    dividend_yield_pct REAL,
    sales_growth_3yr_pct REAL,
    profit_growth_3yr_pct REAL,
    piotroski_score INTEGER,
    updated_at TEXT DEFAULT (datetime('now'))
);

CREATE INDEX idx_ratios_pe ON company_ratios(pe_ratio);
CREATE INDEX idx_ratios_roce ON company_ratios(roce_pct);
CREATE INDEX idx_ratios_mcap ON company_ratios(market_cap_cr);
