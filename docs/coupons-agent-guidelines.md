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

There are five kinds of discount: a percentage, an amount, buy X, get Y, a set at one price (any 3 for ₹500), and a free gift over an amount. Each can have a code, or have none and start by itself.

---

## Farm agents (web dashboard)

**Do not** create new admin endpoints. Use the storefront panel API.

| Method | Path | Permission | Success |
| --- | --- | --- | --- |
| GET | `/api/v1/storefront/coupons` | `crops:view` or `crops:manage` | 200 list |
| GET | `/api/v1/storefront/coupons/{id}/redemptions` | `crops:view` or `crops:manage` | 200, the latest 200 uses |
| GET | `/api/v1/storefront/coupons/{id}/daily-uses` | `crops:view` or `crops:manage` | 200, 30 rows of `day` and `uses`, oldest first. Every use is counted, in the brand's own days |
| GET | `/api/v1/storefront/coupons/{id}/changes` | `crops:view` or `crops:manage` | 200, the latest 200 saves that changed something, newest first: who, when, and the rules before and after. `before` is null when it was made. Coupons from before 2 January 2027 start with their next change |
| POST | `/api/v1/storefront/coupons` | `crops:manage` | 204 |
| PATCH | `/api/v1/storefront/coupons/{id}` | `crops:manage` | 204 |
| DELETE | `/api/v1/storefront/coupons/{id}` | `crops:manage` | 204 |

Auth: farm JWT with `farm_id`. Writes return **204 No Content**, not the created body. Re-list after save.

### Write body (`StorefrontCouponWrite`)

- `code` — alphanumeric, max 20 (case-insensitive). Two coupons can share a code only when their days don't overlap, or when the other has no uses left. Otherwise `409`
- `kind` — `percent`, `amount`, `buy_get`, `set` or `gift`. Always send it. A page from before offers existed leaves it out, and then it can only save a percentage or an amount with a code: changing anything else without it is `409`
- Leave `code` empty and it starts by itself, whatever the kind
- For `percent` and `amount`: exactly one of `percent` (1–100) or `amount` (> 0)
- For `buy_get`: `buyGet`, and no `percent`, `amount` or `maxDiscount`
- For `set`: `set`, and no `percent`, `amount` or `maxDiscount`
- For `gift`: `gift` and `minAmount`, and no `percent`, `amount` or `maxDiscount`
- `publishShiso` / `publishBranded` — at least one true (branded needs active branded add-on)
- Optional: `startsOn` (first day it works; null means from when it is saved), `endsOn` (last day; can't be before `startsOn`), `description` (≤80), `customerEligibility` (`all` \| `new` \| `existing` \| `chosen`), `minAmount`, `paymentMethod` (`any` \| `online` \| `cod`), `maxDiscount` (percent coupons only), `maxUses`

A farm can have 100 codes and offers on or scheduled at once. Ended ones don't count, and turning one back on counts it again. PATCH replaces every field, so send `startsOn` back or the code starts at once.

For `chosen`, send `chosenCustomers`: a list of `{ kind, id }`, where `kind` is `group` (a group the brand saved), `tag` or `person`. Being in one of them is enough. Groups and tags are looked at when someone shops, so a new VIP has it from then on. One that was deleted is for nobody, and the list then says `isGone`. Left out on PATCH, it stays for who it was for. Any other `customerEligibility` clears the list.

### Which products it works on

- `appliesTo` — `all` (default), `only` or `except`. `productIds` — the products for `only` or `except`, at least one. These are whole products (`product_groups` ids), so every size is included
- Leaving `appliesTo` out of a PATCH keeps the saved choice and its products, so a page that doesn't know about them can't widen a code
- The list returns `appliesTo` and `products` (`id` and `name`). An `only` code whose products were all deleted works on nothing. It never falls back to everything

How the money works, in `CouponReach` and `OrderPlacement.TakeOff`:

- The discount comes off the matching items only, and can't be more than they cost. An `amount` comes off once for the order
- `minAmount` counts the whole basket, not only the matching items
- A prepaid plan isn't a product: `only` never works on one, and `except` does
- When staff change an order's items, the same rules run again, with the code's products as they are that day

### Buy X, get Y

`buyGet` holds:

- `buyQuantity`, `getQuantity` — 1 to 999
- `percent` — what comes off the ones they get. 100 is free
- `getFrom` — `same` (the cheapest of what they buy) or `other` (one of the ones below)
- `getProductIds` and `getSizeIds` — what they can get. The first are whole products, so every size is free, even the 1 kg jar. The second are exact sizes. Leaving both out of a PATCH keeps the saved ones. A page that only knows `getProductIds` is told to reload (`409`) when exact sizes are saved, because it would make every size free
- `maxPerOrder` — how many times one order can get it. Null means no end

`appliesTo` and `productIds` say what counts as bought. The sums are in `Orders/CouponRule.cs`:

| Offer | Basket | Comes off |
| --- | --- | --- |
| Buy 2 pickles (₹300), get 1 free | 3 pickles | ₹300 |
| | 2 pickles | Nothing. `nextOffer` says 1 more |
| | 6 pickles | ₹600, or ₹300 with `maxPerOrder` 1 |
| | ₹300, ₹300 and ₹200 | ₹200: always the cheapest |
| Buy 2 pickles, get 1 ghee (₹700) free | 2 pickles and 1 ghee | ₹700 |
| | 2 pickles | Nothing. `nextOffer` says 1 more to get |
| Buy 1, get the next at 50% off | 2 pickles | ₹150 |

- **One discount per order, the biggest one.** Every discount that starts by itself is tried on every basket, whatever its kind. A code they typed must still work, and then the bigger of the two is used. A tie goes to the code
- What an offer gives never counts as bought. Prepaid plans and things that cost nothing never count at all
- If what it gives is deleted, the offer stops. It never gives something else
- The order keeps the offer's words in `storefront_coupon_redemptions.offer`, so editing the offer doesn't change old orders. Exactly one of `code` and `offer` is filled
- An offer's limits are checked again while the order is saved. If someone else took the last use, the answer is `409 total_changed`

The panel repeats these sums in `apps/web/src/components/orders/change-items-words.ts`, with the same cases as `BuyGetTests.ItTakesTheCheapestOff`. Change both together.

### A set at one price

`set` holds:

- `quantity` — how many make a set, 2 to 999. Different products and sizes can be mixed
- `price` — what the whole set costs, above 0. Not what comes off
- `takes` — when prices differ, `costliest` makes the set from the costliest ones, so the customer saves more, and `cheapest` from the cheapest
- `maxPerOrder` — how many sets one order can have. Null means no end

`appliesTo` and `productIds` say what counts. The sums are in `PriceSet`, in `Orders/CouponRule.cs`:

| Offer | Basket | They pay |
| --- | --- | --- |
| Any 3 for ₹500, costliest | ₹250, ₹200, ₹180 and ₹150 | ₹650 |
| Any 3 for ₹500, cheapest | The same | ₹750 |
| Any 3 for ₹500 | 2 at ₹200 | ₹400. `nextOffer` says 1 more |
| | 3 at ₹150 | ₹450. A set never costs more than it would without |
| | 7 at ₹200 | ₹1,200: two sets and one more, or ₹1,300 with `maxPerOrder` 1 |

- Items too cheap to make a set worth it are passed by, so adding something small never takes the discount away
- What a set takes off is shared across its items by price, to the paisa, so bills and returns add up
- In the database it's `buy_quantity`, `amount`, `set_takes` and `max_sets` on `storefront_coupons`

The panel repeats these too, with the same cases as `PriceSetTests.ASetCostsWhatItSays`.

### A free gift over an amount

`gift` holds `sizeIds`: the exact sizes to choose from, in the brand's order. Each needs a price. Leaving it out of a PATCH keeps the saved ones. `minAmount` is what they have to spend, and everything they buy counts, so `appliesTo` is always `all`.

**The first gift in stock goes in by itself.** They can pick another one from the list, or take it out. For a gift over ₹999, with ghee 100 g (₹150) first and then honey 50 g (₹80):

| Basket | What happens |
| --- | --- |
| ₹1,050 | Ghee goes in, and they pay ₹1,050 |
| ₹999 | The same. The exact amount is enough |
| ₹940 | No gift. `nextOffer.spendMore` is 59 |
| Ghee is sold out, or they're buying the last one | Honey goes in |
| Both are sold out | No gift, and no `nextOffer` for it |
| They take it out (`noGift`) | It stays out, and the next best discount is tried |
| They typed a code worth ₹210 | The code is used, the gift is out, and `giftNotUsed` is `better_code` |
| They picked the honey, and typed a code worth ₹100 | The honey stays. A gift counts as what the first one is worth, or picking a cheaper one would lose it |

- On the order it's a line of its own (`sales_order_lines.is_gift`), at its usual price with 100% off. So it takes stock, is on the bill at ₹0, and a return gives back ₹0
- It never counts towards `minAmount`, free delivery or the minimum order, and isn't in `subtotal` or `discount`
- A gift doesn't have to be for sale in the app
- When staff change the order, the gift stays while the other items still come to `minAmount`, whatever the coupon has become since. Below that it comes off, and goes back in stock. Staff can take it off, but can't change how many or its price
- The sums are in `FreeGift` (`Orders/CouponRule.cs`), and which one is given in `StorefrontCouponPricing.Gifts.cs`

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

Omit `couponCode`, send `null`, or `""` for no code (Mobbin “remove”). An offer that starts by itself still comes off.

Send `method` (`online` \| `cod`) as soon as they have picked one. Until then, an offer that needs one way to pay isn't counted, so the total never goes up later.

### Produce place

`POST /api/v1/app/checkout` — same basket fields plus `method` (`online` \| `cod`) and `clientRequestId`. Send the **same** `couponCode` that quote accepted. Changing the code with the same idempotency key is `422`.

**Always send `expectedTotal`**, the `total` the shopper saw. An offer can end, or reach its limit, while they check out. Then the answer is `409` with `code: total_changed` and nothing is placed. Show the new `total` (or quote again when it's `null`) and let them agree first. Without `expectedTotal` the order is placed at today's price, and they could pay more than they saw.

### A free gift in the basket

The quote's `gift` is the one that goes in: `{ productId, name, choices: [{ productId, name, price, imageUrl }] }`. Show it as a row of its own that says “Free gift”, with a way to change it when there's more than one choice, and a way to take it out. Never add it to `lines`.

- Send `giftProductId` for the one they picked, or `noGift: true` when they took it out. Keep sending it on every quote, and on checkout
- On checkout, send the `productId` from the last quote as `giftProductId`. If it ran out while they were paying, the answer is `409` with `code: gift_changed` and nothing is placed. `giftProductId` in the answer is the one they'd get now, or `null`. Show that first
- Without either field the order still gets its gift, and it could be another one than they saw
- A gift that came with a typed code goes when the code is removed, so `noGift` doesn't touch it
- If the last one is sold in the same second, checkout says it's sold out, as for anything else. Quote again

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

Same money fields as produce quote. Clear `couponCode` and quote again to remove. A percentage or an amount that starts by itself comes off a plan too, as its code would. A buy X, get Y, a set and a free gift need products.

### Prepaid place

`POST /api/v1/app/prepaid-checkout` — same card fields plus `clientRequestId` (and optional `method: online`). Send the **same** `couponCode`, and `expectedTotal` as on produce checkout. Prepaid is always online; a coupon with `paymentMethod: cod` returns `payment_method`.

### Response money fields

| Field | Meaning |
| --- | --- |
| `subtotal` | Merchandise before tax **and before** the coupon (produce lines or card price), without a free gift |
| `discount` | Rupees off merchandise (`0` when none, and for a free gift) |
| `appliedCouponCode` | Applied code, or `null` |
| `appliedOffer` | The discount that started by itself, in words: `Buy 2, get 1 free`, `Any 3 for ₹500`, `Free gift`, `10% off, up to ₹200` or `₹100 off`. Or `null`. Never filled together with `appliedCouponCode` |
| `couponNotUsed` | `better_offer` when a good code was left out because an offer takes more off. Keep the code in its box and say so |
| `nextOffer` | When nothing is off yet, the nearest one: `{ id, title, buyMore, getMore, spendMore }`. Either items are missing, for “Add 1 more”, or only the amount is, and then `spendMore` is above 0, for “Spend ₹119 more”. Never both. Items come first. The shopper adds the free item too |
| `gift` | The free gift in the order, or `null`. On a placed order it's `{ productId, name }` |
| `giftNotUsed` | `better_code` when the code they typed is worth more than the gift they'd have. Say that the code is used instead |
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
| `quantity` | Add more to use this promo. Only for a buy X, get Y or a set with a code |
| `no_saving` | These already cost less than this promo. Only for a set with a code |
| `gift_sold_out` | This promo's free gifts have run out. Only for a free gift with a code |
| `min_amount` | Order does not meet the minimum for this code |
| `eligibility` | This promo is not for your account. Also sent for one that's only for chosen customers, before anything about the basket |
| `payment_method` | This promo needs a different payment method |
| `max_uses` | This promo is no longer available |

`GET /api/v1/app/{organizationId}/coupons` returns `appliesTo` and `productIds`. Those are the ids a basket line sends as `productId`, for every size of the chosen products.

The same answer has `offers`: the ones that start by themselves, with `id`, `title` and the same fields as a code. They are never in `coupons`, so an app that only knows codes doesn't show an empty one. Use `productIds` and `buyGet.getProductIds` to label products. On both lists, `buyGet` is filled for a buy X, get Y, `set` for a set and `gift` for a free gift, and then `percent` and `amount` are null.

Do **not** invent client-side discount math. Always re-quote after apply/remove.

### UI checklist (Mobbin)

1. Entry: “Have a promo code?” / “Add promo code”
2. Apply CTA + loading
3. Inline error from `errors.couponCode`
4. Success: chip with code + remove (clear code, re-quote)
5. Totals refresh: show `discount` line and new `total`
6. One discount per order — no stacking, and the biggest wins
7. Same pattern on produce checkout and prepaid card review

### Out of scope for client agents

- Gift cards, free-shipping coupon type, offer wallets, adding the free item of a buy X, get Y for the shopper
- Treating Shiso demo `Promotion` models as the source of truth — use this API only

### OpenAPI

Consumer contract: `MicroFarmManager-DB` → `docs/branded-app-consumer-api.openapi.yaml` (produce and prepaid quote/checkout `couponCode`, money `discount` / `appliedCouponCode`).
