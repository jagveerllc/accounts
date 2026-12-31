// Never include credentials here. Keep the operator file private even when the source is public.
const international = new Set('AT AU BE BG CA CH CY CZ DE DK EE ES FI FR GB GR HR HU IE IT LI LT LU LV MT NL NO PL PT RO SE SG SI SK US'.split(' '));
const country = value => typeof value === 'string' && /^[A-Z]{2}$/.test(value);
const currency = value => typeof value === 'string' && /^[a-z]{3}$/.test(value);
const id = value => typeof value === 'string' && /^[a-z0-9][a-z0-9_-]{0,62}$/.test(value);
const flag = value => typeof value === 'boolean';
const number = value => Number.isSafeInteger(value) && value >= 0;
const string = value => typeof value === 'string' && value.trim().length > 0;
function requireField(valid, field) {
  if (!valid) throw new Error('Invalid marketplace ' + field);
}
function fields(obj, names) {
  const allowed = names.split(' ');
  requireField(obj && typeof obj === 'object' && !Array.isArray(obj) &&
    Object.keys(obj).length === allowed.length && allowed.every(name => Object.hasOwn(obj, name)), 'fields');
}
function entries(obj) {
  requireField(obj && typeof obj === 'object' && !Array.isArray(obj), 'mapping');
  return Object.entries(obj);
}

export function configureMarketplace(files, policy) {
  const input = files['installation.json'];
  const { Products, ProductDescriptors } = files['catalog.json'];
  const creatorFields = Object.hasOwn(policy, 'CreatorMarketplace')
    ? ' CreatorMarketplace CreatorTerms CreatorTermsUrl CreatorProducts' : '';
  const pinned = creatorFields && Object.hasOwn(policy, 'ExpectedCreatorPolicy');
  fields(policy, 'Enabled Live AcceptOrders ReleaseTransfers ReserveShares InstallationId OperatorCountry PlatformAccount PublishableKey RefundDays Routes SaleFees TipFees MinimumPurchase Offers' + creatorFields + (pinned ? ' ExpectedCreatorPolicy' : ''));
  requireField(input.billing === 'stripe' && input.installationId === policy.InstallationId, 'installation');
  requireField([policy.Enabled,policy.Live,policy.AcceptOrders,policy.ReleaseTransfers,policy.ReserveShares].every(flag) &&
    (policy.Enabled || !(policy.AcceptOrders || policy.ReleaseTransfers)), 'switches');
  requireField(/^acct_[A-Za-z0-9]+$/.test(policy.PlatformAccount) && country(policy.OperatorCountry) &&
    (policy.Live ? /^pk_live_[A-Za-z0-9]+$/ : /^pk_test_[A-Za-z0-9]+$/).test(policy.PublishableKey), 'Stripe profile');
  requireField(number(policy.RefundDays) && policy.RefundDays <= 365 && Array.isArray(policy.Routes), 'refund window');
  const seen = new Set();
  const allowed = new Set();
  for (const r of policy.Routes) {
    fields(r, 'OperatorCountry CreatorCountry BankCountry Currency SettlementCurrency Approved FullAgreement MaxDelayDays Evidence');
    const key = r.CreatorCountry + '/' + r.Currency;
    requireField(!seen.has(key) && flag(r.Approved) && flag(r.FullAgreement) && number(r.MaxDelayDays) &&
      r.OperatorCountry === policy.OperatorCountry && country(r.CreatorCountry) && r.BankCountry === r.CreatorCountry &&
      currency(r.Currency) && currency(r.SettlementCurrency) && typeof r.Evidence === 'string', 'payout route');
    seen.add(key);
    if (!r.Approved) continue;
    requireField(string(r.Evidence) && policy.RefundDays <= r.MaxDelayDays && (r.OperatorCountry === r.CreatorCountry ||
      (r.FullAgreement && international.has(r.OperatorCountry) && international.has(r.CreatorCountry))), 'route approval');
    allowed.add(r.Currency);
  }
  if (creatorFields) {
    const { CreatorMarketplace: enabled, CreatorProducts: products, CreatorTermsUrl: address } = policy;
    const url = typeof address === 'string' && URL.canParse(address) ? new URL(address) : null;
    requireField(flag(enabled) && id(policy.CreatorTerms) && url?.protocol === 'https:' && address.length <= 500 &&
      !url.username && !url.password && !url.hash && !url.search, 'creator agreement');
    requireField(Array.isArray(products) && new Set(products).size === products.length &&
      products.every(p => id(p) && Object.hasOwn(input.instances, p)), 'creator products');
    requireField(!enabled || products.every(p => ProductDescriptors[Products[p].ProductId].marketplace),
      'creator products: the product descriptor says what people can sell (marketplace.items)');
    if (pinned) {
      const pin = policy.ExpectedCreatorPolicy;
      fields(pin, 'Terms BasisPoints MinimumCents MaximumCents PayoutCents HoldDays RefundDays');
      requireField(pin.Terms === policy.CreatorTerms && number(pin.BasisPoints) && pin.BasisPoints <= 5000 &&
        number(pin.MinimumCents) && pin.MinimumCents >= 50 && number(pin.MaximumCents) &&
        pin.MaximumCents >= pin.MinimumCents && pin.MaximumCents <= 999999 && number(pin.PayoutCents) &&
        pin.PayoutCents <= 1000000 && number(pin.RefundDays) && number(pin.HoldDays) &&
        pin.RefundDays <= pin.HoldDays && pin.HoldDays <= 90, 'creator policy');
    }
    if (enabled) {
      requireField(policy.Enabled && products.length && policy.OperatorCountry === 'US' &&
        policy.Routes.some(r => r.Approved && r.CreatorCountry === 'US' && r.Currency === 'usd' &&
          r.SettlementCurrency === 'usd' && r.MaxDelayDays >= 14), 'creator route');
    }
  }
  for (const fees of [policy.SaleFees, policy.TipFees]) {
    for (const [code, fee] of entries(fees)) {
      fields(fee, 'BasisPoints Minimum');
      requireField(currency(code) && number(fee.BasisPoints) && fee.BasisPoints <= 10000 && number(fee.Minimum), 'fee');
    }
  }
  for (const [code, floor] of entries(policy.MinimumPurchase))
    requireField(currency(code) && number(floor) && floor > 0, 'minimum purchase');
  for (const [key, o] of entries(policy.Offers)) {
    fields(o, 'Product Resource Label Kind CreatorSub Currency Amount Revision Enabled');
    requireField(id(key) && id(o.Product) && Object.hasOwn(input.instances, o.Product) && id(o.Resource) && flag(o.Enabled) &&
      string(o.Label) && o.Label.length <= 120 && string(o.CreatorSub) && number(o.Revision) && o.Revision > 0 &&
      ['monthly','yearly','tip','sale'].includes(o.Kind) && currency(o.Currency), 'offer');
    if (o.Enabled && o.Kind !== 'tip') {
      const protectedResources = input.instances[o.Product].config?.commerce?.resources ?? {};
      requireField(Object.values(protectedResources).includes(o.Resource), 'instance resource mapping');
    }
    const fee = (o.Kind === 'tip' ? policy.TipFees : policy.SaleFees)[o.Currency];
    requireField(fee && number(o.Amount) && o.Amount <= 99999999 &&
      o.Amount >= (policy.MinimumPurchase[o.Currency] ?? 1) &&
      o.Amount > Math.max(fee.Minimum, Math.round(o.Amount * fee.BasisPoints / 10000)), 'creator earnings');
    requireField(!policy.AcceptOrders || !o.Enabled || allowed.has(o.Currency), 'payout currency');
  }
  requireField(!policy.Enabled || (!policy.PlatformAccount.endsWith('REPLACE') &&
    !policy.PublishableKey.endsWith('REPLACE')), 'example credentials');
  // Accounts asks these apps before each checkout, and doesn't start without the address and the key for it.
  const asked = new Set([
    ...(policy.CreatorMarketplace ? policy.CreatorProducts : []),
    ...Object.values(policy.Offers).filter(o => o.Enabled && o.Kind !== 'tip' &&
      ProductDescriptors[Products[o.Product].ProductId].marketplace).map(o => o.Product),
  ]);
  if (policy.AcceptOrders && asked.size) files['operations.json'].deliveryChecks = [...asked].sort();
  files['accounts.values.json'].config.extraAppSettings.Marketplace = policy;
  files['appsettings.extra.json'].Marketplace = policy;
  if (policy.Enabled) files['compose.json'].services.web.environment.CSP_MARKETPLACE = 'on';
  return files;
}
