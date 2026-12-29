# P03 — Oracle زیان بدترین‌حالت (W_i)

**وضعیت:** قرارداد پیشنهادی برای تکمیل O-2؛ نیازمند تصمیم دربارهٔ DD مصرف‌شده و کالیبراسیون profile. `W_i` مقدار تضمین‌شدهٔ حداکثر زیان واقعی نیست.

## تعریف پیشنهادی

برای Deal/commitment `i` و سناریوی محدود و نسخه‌دار `s`، همهٔ prefixهای ممکن fill نردبان، وضعیت فعلی position، سفارش‌های باز و مقادیر باقی‌مانده ارزیابی می‌شوند. `TerminalLoss(i,s,p)` تغییر خالص equity مدیریت‌شده از snapshot مبنا تا terminal stress exit یا liquidation در branch `p` است؛ هزینه‌های cashflow واقعی/مدل‌شده و mark-price PnL با علامت درست محاسبه می‌شوند. هزینه‌ای که قبلاً در realized ledger منظور شده دوباره افزوده نمی‌شود.

```text
W_i = max over s∈S_i, p∈P_i  max(0, TerminalLoss(i,s,p))
```

این فرمول تنها اگر `S_i` envelope کامل و finite برای `H_required` باشد عدد می‌دهد. `H_effective` نباید کوتاه‌تر از `H_required` شود. موارد لازم در profile: entry/average price، fill prefixes، adverse price path/trigger، executable exit VWAP یا نسخهٔ معتبر depth model، residual gap بدون هم‌پوشانی با slippage، close fee برای کل باقی‌مانده، adverse funding رویدادبه‌رویداد، liquidation branch و fee، maintenance tiers، leverage/margin mode، symbol/account/environment، P02 units/rounding، زمان پوشش، data hash و calibration/OOS status.

اگر قیمت خروج stress به‌صورت VWAPِ شامل gap استفاده شده، `Slip` یا `Gap` همان مسیر دوباره جمع نمی‌شود. اگر decomposition جداست، Slip فقط impact تا depth معتبر و Gap فقط residual بعد از آن depth است. `C(i,s)` reserve نقدی مطابق `04 §5.1` جدا می‌ماند؛ در total-loss oracle هر fee/funding/slippage/gap را یک‌بار می‌شماریم، نه دوباره در W و هزینهٔ خود W. برای gate نقدینگی می‌توان همان cash cost را در `R_stress` نیز به عنوان دفتر مستقل cash requirement نگه داشت؛ این‌ها دو limit مختلف‌اند و نباید به یک مقدار جمع‌شدهٔ واحد تبدیل شوند.

## افق و خروج

O-8 defaults ثبت‌شده: هشدار 7 روز، توقف افزودن AO پس از 14 روز و پس از funding پرداخت‌شده به 10% از allowance؛ رفتار نهایی hold/alert و close دستی است. این قواعد به‌تنهایی افق نهایی خروج را کران‌دار نمی‌کنند. تا برآوردگر H، تأخیر خروج/reconcile و exit/liquidation bound معتبر نباشد، W عددی `UNKNOWN` است؛ افق 14 روز را به‌عنوان حداکثر مدت Deal فرض نکنید.

## مشخصات طرف معامله و sizing

WEEX V3 riskLimits می‌تواند tierهایی مانند notionalCap و maintenance ratio را مستند کند، اما mapping آن‌ها به Cross portfolio liquidation و oracle کامل W را ثابت نمی‌کند. مقدار liquidation price صفر، tier ناموجود/کهنه، available balance ناقص، quantity contract value یا گام ناشناخته، funding/fee unknown، عمق خروج ناکافی، fill ambiguity یا external position غیرقابل‌شمارش ⇒ `W_i=UNKNOWN`, `admission=REJECT`, `Auto=0`.

## حدود ادعا

P03 می‌تواند finite بودن محاسبه در fixture مصنوعی را بررسی کند؛ سود/زیان واقعی را تضمین نمی‌کند. Gap فراتر از envelope، halt، محدودیت venue، خروج تأخیرخورده و host down ممکن است loss را از W عبور دهد. سقف 200 USDT notional به هیچ‌وجه maximum-loss cap نیست. `W_i` برای O-2 sizing است و به تنهایی breaker یا liquidation protection نیست.
