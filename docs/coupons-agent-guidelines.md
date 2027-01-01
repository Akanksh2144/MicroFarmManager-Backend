# Coupons — guidelines for developer agents

Paste this into farm-dashboard or consumer-app agents. Do not invent a second coupon system. Do not edit Shiso or branded apps unless the user names that app in the request.

## What exists

| Layer | Status |
| --- | --- |
| Farm admin CRUD | Live: `GET/POST/PATCH/DELETE /api/v1/storefront/coupons` |
| Produce redeem | `POST /api/v1/app/quote` + `/checkout` with optional `couponCode` |
| Prepaid redeem | `POST /api/v1/app/prepaid-quote` + `/prepaid-checkout` with optional `couponCode` |
| SaaS billing coupon | Unrelated: `POST /api/v1/billing/coupon` (farm pays MFM) |

Base API: `https://api.microfarmmanager.com` (local: farm env `API_URL`).

The same farm code applies to **either** checkout path. Discount is on the merchandise amount (produce lines or prepaid card `price_total`). Delivery fee is never discounted. A code for chosen products takes money off those only.

---

## Farm agents (web dashboard)

**Do not** create new admin endpoints. Use the storefront panel API.

| Method | Path | Permission | Success |
| --- | --- | --- | --- |
| GET | `/api/v1/storefront/coupons` | `crops:view` or `crops:manage` | 200 list |
| POST | `/api/v1/storefront/coupons` | `crops:manage` | 204 |
| PATCH | `/api/v1/storefront/coupons/{id}` | `crops:manage` | 204 |
| DELETE | `/api/v1/storefront/coupons/{id}` | `crops:manage` | 204 |

Auth: farm JWT with `farm_id`. Writes return **204 No Content**, not the created body. Re-list after save.

### Write body (`StorefrontCouponWrite`)

- `code` — alphanumeric, max 20 (case-insensitive). Two coupons can share a code only when their days don't overlap, or when the other has no uses left. Otherwise `409`
- Exactly one of `percent` (1–100) or `amount` (> 0)
- `publishShiso` / `publishBranded` — at least one true (branded needs active branded add-on)
- Optional: `startsOn` (first day it works; null means from when it is saved), `endsOn` (last day; can't be before `startsOn`), `description` (≤80), `customerEligibility` (`all` \| `new` \| `existing`), `minAmount`, `paymentMethod` (`any` \| `online` \| `cod`), `maxDiscount` (percent coupons only), `maxUses`

A farm can have 100 coupons on or scheduled at once. Ended ones don't count, and turning one back on counts it again. PATCH replaces every field, so send `startsOn` back or the code starts at once.

### Which products it works on

- `appliesTo` — `all` (default), `only` or `except`. `productIds` — the products for `only` or `except`, at least one. These are whole products (`product_groups` ids), so every size is included
- Leaving `appliesTo` out of a PATCH keeps the saved choice and its products, so a page that doesn't know about them can't widen a code
- The list returns `appliesTo` and `products` (`id` and `name`). An `only` code whose products were all deleted works on nothing. It never falls back to everything

How the money works, in `CouponReach` and `OrderPlacement.TakeOff`:

- The discount comes off the matching items only, and can't be more than they cost. An `amount` comes off once for the order
- `minAmount` counts the whole basket, not only the matching items
- A prepaid plan isn't a product: `only` never works on one, and `except` does
- When staff change an order's items, the same rules run again, with the code's products as they are that day

The panel's screen is the Discounts page (`/discounts`, `apps/web/src/components/discounts/`), which lists codes beside products on offer. Codes are made, edited and ended there. Adapt that page instead of adding another.

---

## Consumer agents (Shiso / branded app)

Cart stays **on the device**. There is no server cart session and no `POST /coupons/apply` resource. Redeem by sending the code on quote and checkout for that path.

### Auth

Same as checkout today: consumer bearer access token after OTP; branded app id `branded:<organization uuid>`; publishable `apikey` on Auth/PostgREST calls. Quote and checkout hit the **API host**, not PostgREST.

### Produce preview

`POST /api/v1/app/quote`

```json
{
  "scope": "branded",
  "organizationId": "<farm uuid>",
  "addressId": "<saved address uuid>",
  "deliveryDate": "2026-11-23",
  "couponCode": "GREENS10",
  "lines": [{ "productId": "<uuid>", "quantity": 2 }]
}
```

Omit `couponCode`, send `null`, or `""` for no discount (Mobbin “remove”).

### Produce place

`POST /api/v1/app/checkout` — same basket fields plus `method` (`online` \| `cod`) and `clientRequestId`. Send the **same** `couponCode` that quote accepted. Changing the code with the same idempotency key is `422`.

### Prepaid preview

`POST /api/v1/app/prepaid-quote`

```json
{
  "scope": "branded",
  "organizationId": "<farm uuid>",
  "variantId": "<card uuid>",
  "addressId": "<saved address uuid>",
  "deliveryWeekday": 1,
  "varieties": ["Amaranth"],
  "couponCode": "GREENS10"
}
```

Same money fields as produce quote. Clear `couponCode` and quote again to remove.

### Prepaid place

`POST /api/v1/app/prepaid-checkout` — same card fields plus `clientRequestId` (and optional `method: online`). Send the **same** `couponCode`. Prepaid is always online; a coupon with `paymentMethod: cod` returns `payment_method`.

### Response money fields

| Field | Meaning |
| --- | --- |
| `subtotal` | Merchandise before tax **and before** the coupon (produce lines or card price) |
| `discount` | Rupees off merchandise (`0` when none) |
| `appliedCouponCode` | Applied code, or `null` |
| `tax` | After coupon |
| `deliveryFee` | Never discounted by a coupon |
| `total` | Pay amount |

When merchandise + delivery after the coupon is **under ₹1**, quote still returns `total: 0` and `discount` / `appliedCouponCode` as usual. Place succeeds as a free order (see below). Show **Place order**, not **Pay**.

Free-delivery and minimum-order rules (produce only) use the **pre-coupon** product subtotal.

### Free (100%) coupon place

When `total` from quote is under ₹1 (typical 100% off merchandise with free or zero delivery):

- `POST /checkout` and `POST /prepaid-checkout` return **201** with `status: confirmed`, `paymentStatus: paid`, `total: 0`, and `payment: null`
- Do **not** open a payment sheet. Treat this as complete success, not “Payment Incomplete”
- Coupon redemption is recorded; replay with the same `clientRequestId` returns the same order with `payment: null`
- Prepaid: the purchase leaves `awaiting_payment` (moves to `awaiting_confirmation`, or `active` when the farm auto-activates)

A 100% coupon still leaves delivery unpaid if a delivery fee applies — only a **₹0 total** is free checkout.

### Coupon errors (`400` validation problem)

Read `errors.couponCode[0]`:

| Code | UI copy (example) |
| --- | --- |
| `not_found` | Promo code not found. Also sent for a code that hasn't started, so a launch stays secret |
| `expired` | This promo has ended |
| `products` | This promo doesn't work on anything in your basket |
| `min_amount` | Order does not meet the minimum for this code |
| `eligibility` | This promo is not for your account |
| `payment_method` | This promo needs a different payment method |
| `max_uses` | This promo is no longer available |

`GET /api/v1/app/{organizationId}/coupons` returns `appliesTo` and `productIds`. Those are the ids a basket line sends as `productId`, for every size of the chosen products.

Do **not** invent client-side discount math. Always re-quote after apply/remove.

### UI checklist (Mobbin)

1. Entry: “Have a promo code?” / “Add promo code”
2. Apply CTA + loading
3. Inline error from `errors.couponCode`
4. Success: chip with code + remove (clear code, re-quote)
5. Totals refresh: show `discount` line and new `total`
6. One coupon per order — no stacking
7. Same pattern on produce checkout and prepaid card review

### Out of scope for client agents

- Gift cards, free-shipping coupon type, offer wallets, auto-applied deals
- Treating Shiso demo `Promotion` models as the source of truth — use this API only

### OpenAPI

Consumer contract: `MicroFarmManager-DB` → `docs/branded-app-consumer-api.openapi.yaml` (produce and prepaid quote/checkout `couponCode`, money `discount` / `appliedCouponCode`).
