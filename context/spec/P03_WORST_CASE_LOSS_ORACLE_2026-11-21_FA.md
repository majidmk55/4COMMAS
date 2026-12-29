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

## الحاقیهٔ مالک: پذیرش چارچوب تحلیلی `W/H_W` — 2026-12-29

**دامنه و تاریخچه.** تصمیم مالک 2026-12-29 چارچوب تحلیلی موجود `W/H_W` را برای مبنای طراحی/پذیرش ریسک می‌پذیرد، Oracle و تحلیل W3 موجود را مرجع می‌داند و تکرار تحلیل را منع می‌کند. این الحاقیه وضعیت پذیرش چارچوب و O-2 را روشن می‌کند و روش‌های موجود را بدون گسترش یا تغییر تکمیل‌گرانه بازمی‌گوید؛ متن پیشین حفظ می‌شود و فقط توصیف وضعیت پیش از تصمیم جدید تاریخی تلقی می‌شود. O-2 طبق تصمیم مالک 2026-12-07 بسته است: `W_candidate ≤ 0.05 × B − ΣW_open`، بدون کسر جداگانه بابت DD مصرف‌شده. P03 همچنان `CONDITIONAL`، B05/W3 همچنان `OPEN` و پذیرش ریسک تولیدی همچنان برقرار نشده است.

**روش `W_i`.** فرمول موجود `W_i = max over s∈S_i, p∈P_i max(0, TerminalLoss(i,s,p))` و الزام envelope محدود، کامل و نسخه‌دار حفظ می‌شود. سناریوها باید اجزای موجود در متن Oracle را پوشش دهند؛ هر fee/funding/slippage/gap در total-loss oracle یک‌بار شمرده می‌شود و cash reserve `C(i,s)` از `W_i` جدا می‌ماند. `W_i` حد یا تضمین حداکثر زیان واقعی نیست.

**روش افق.** طبق `04_CALCULATIONS_DRAFT_2026-11-08_FA.md §5.1`، `H_required` از برآورد train-only مدت باقیماندهٔ نگهداری، مشروط بر سن/وضعیت فعلی Deal، به‌علاوهٔ تأخیر خروج/reconciliation ثبت‌شده، استخراج می‌شود؛ با مدت باقیماندهٔ hold/close که صریحاً زمان‌بندی شده مقایسه و مقدار بزرگ‌تر انتخاب می‌شود. `H_supported` باید از دادهٔ معتبر، تازه و منطبق با همان پروفایل پشتیبانی شود. فقط اگر همهٔ ورودی‌ها معتبر/تازه و `H_supported ≥ H_required` باشند، `H_effective=H_required`؛ در غیر این صورت `RESERVE_HORIZON_UNSUPPORTED`، reserve=`UNKNOWN` و admission reject/Auto allocation=0. افق برای جا شدن در پوشش داده کوتاه نمی‌شود. منابع بررسی‌شده `H_W` را صریحاً معادل `H_required` یا `H_effective` نمی‌دانند؛ این اصطلاحات با هم یکی فرض نمی‌شوند.

**هزینه‌ها.** هزینهٔ تحقق‌یافته از رخداد واقعی ledger با مقدار، علامت، ارز، زمان و منبع همان رخداد گرفته می‌شود. برای هزینهٔ متغیر آینده، از جمله funding، میانگین فقط روی دادهٔ واقعاً منطبق با نماد، نوع/جهت exposure، محیط و بازهٔ holding برآورد می‌شود؛ میانگین به‌تنهایی حد adverse/tail نیست. sampling window، وزن‌دهی، قواعد دادهٔ ناقص/کفایت و سناریوی adverse فقط در صورت تعیین‌شدن در منبع معتبر/پذیرفته‌شده و قابل‌اعمال استفاده می‌شوند؛ در غیر این صورت `UNKNOWN` می‌مانند و عدد/روش تازه‌ای حدس زده نمی‌شود. پنجره‌های funding 24h/168h در پروتکل P5-C صرفاً مقایسه‌های اکتشافی‌اند و P99 پیشنهاد تاریخیِ تأییدنشده است؛ هیچ‌کدام پارامتر اجرایی پذیرفته‌شده نیستند.

**اثر فنی.** این پذیرش چارچوب، احراز هویت حساب، کامل‌بودن snapshot و `W_open`، منبع/تازگی/واحد داده‌ها، قراردادهای WEEX quantity/margin/liquidation، پروفایل عددی تولیدی یا candidate qualification را اثبات نمی‌کند. دادهٔ لازم missing/stale/conflicting/mismatched/out-of-envelope بماند `UNKNOWN` و risk admission fail-closed. این ثبت هیچ مجوز build، test، startup، اتصال، حساب، order یا trading اضافه نمی‌کند.

**منابع و وزن شواهد.** `../00_baseline/OWNER_APPROVED_CONSOLIDATED_POLICY_DECISIONS_2026-12-28_FA.md` (الحاقیهٔ 2026-12-29، §§ W/H_W و variable cost); `P03_RISK_ADMISSION_CONTRACT_2026-11-21_FA.md` §2 (O-2); همین P03 Oracle; `04_CALCULATIONS_DRAFT_2026-11-08_FA.md` §5.1 و الحاقیهٔ 2026-11-17; `../research/P5_C_RESERVE_STRESS_CALIBRATION_PROTOCOL_2026-11-14_FA.md`; `../OPEN_ISSUES.md` وضعیت جاری P03/W3. اسناد `../../../4Commas.App.WEEX-Integration-Isolated-2026-12-24/evidence/execution-2026-12-24/w3_b04_b05_autonomous_resolution/W_BOUNDED_RISK_MODEL.md`, `../../../4Commas.App.WEEX-Integration-Isolated-2026-12-24/evidence/execution-2026-12-24/w3_b04_b05_autonomous_resolution/W_OPEN_COMPLETENESS_CONTRACT.md` و `../../../4Commas.App.WEEX-Integration-Isolated-2026-12-24/evidence/execution-2026-12-24/w3_b04_b05_autonomous_resolution/ACCOUNT_SNAPSHOT_CONTRACT.md`, شواهد proposal و candidate-specific غیرcanonical هستند و بر منابع Owner/canonical تقدم ندارند.
