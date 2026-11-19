# Sensitive-data protection

How `Simform.Data.Auditing` keeps secrets and sensitive business data out of the audit trail, how a
Simform application configures which properties that applies to, and what to weigh before deciding
what an audit snapshot should be allowed to contain in the first place.

---

## 1. The core rule: safe by default, then made specific to your domain

`AuditOptions.SensitivePropertyNames` — the list of property names treated as sensitive — **starts
pre-populated** with `AuditingDefaults.CommonSensitivePropertyNames`: `Password`, `PasswordHash`,
`PasswordSalt`, `Token`, `RefreshToken`, `AccessToken`, `Secret`, `ClientSecret`, `ApiKey`,
`PrivateKey`, `Ssn`, `SocialSecurityNumber`, `CreditCard`, `CardNumber`, `Cvv`, `Cvc`, `Passphrase`,
`Passcode`, `Pin`, `Otp`, `SecurityStamp`, `AuthenticatorKey`, `RecoveryCode`, `RecoveryCodes`,
`Credential`, `Credentials`, `ConnectionString`. With zero configuration, a property whose name contains one of those as a whole
word or run of words is masked wherever it appears — `UserPassword`, `ResetToken` and
`client_secret` included (matching rules in §2).

This is a deliberate, load-bearing decision (made in 3.0.0 — earlier versions defaulted to an empty
list, see [`IMPLEMENTATION-NOTES.md`](IMPLEMENTATION-NOTES.md) §5 and §16):

- **Audit rows are immutable.** A credential written into an append-only table cannot be taken back
  out — that is the whole point of the table. A default that captures `PasswordHash` in clear text
  until someone remembers to configure otherwise is a default that leaks, permanently.
- **The two failure modes are not symmetric.** Over-masking is visible — someone reading the trail
  sees `"***"` where they expected a value — and fixable with one line of configuration. Under-masking
  is neither: nothing errors, nothing logs, and the secret is already in every backup.

A name list is still a guess about your domain, not a security control on its own. A property named
`Secret` on a type you do not fully control might be a game's daily unlock code rather than a
credential, so the defaults are easy to opt out of. And the list cannot know your domain's own
sensitive names — a `NationalId`, a `Salary`, an internal `SecurityAnswer` — so those must still be
added by the application. Everything else in this document is about how you shape the default to the
properties that matter in your application.

---

## 2. Two mechanisms, as required

### Mechanism 1 — attribute-based exclusion

```csharp
public sealed class UserAccount
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;

    [AuditMasked]                    // captured, but the value is replaced with "***"
    public string RecoveryCode { get; set; } = string.Empty;

    [AuditIgnore]                    // not captured at all — the property does not appear
    public string InternalNotes { get; set; } = string.Empty;
}
```

`[AuditMasked]` and `[AuditIgnore]` are explicit, per-property statements on the type itself. They
carry none of the "blind by name" risk in §1, because they were written by someone who looked at that
specific property and decided.

### Mechanism 2 — global/configuration-based exclusion

Two independent configuration surfaces, for two different needs:

**a. Name-based masking**, for the credential and token shapes that recur across almost every
application — exactly the properties named in the brief for this feature:

```csharp
services.AddDataAuditing(options =>
{
    // The curated preset — Password, PasswordHash, RefreshToken, AccessToken, Secret, ApiKey and a
    // handful of closely related names — is already in the list. Anything specific to your domain
    // goes on top, by the same mechanism:
    options.SensitivePropertyNames.Add("NationalId");
    options.SensitivePropertyNames.Add("BankAccountNumber");

    // A property the word match catches but that holds nothing secret is exempted by exact name:
    options.NonSensitivePropertyNames.Add("TokenCount");

    // A default *word* that is not sensitive in your domain can be removed from the list:
    options.SensitivePropertyNames.Remove("Secret");
});
```

Removing an entry only stops that word from matching; it does not unmask a property another entry
still matches. Removing `"RefreshToken"` leaves `RefreshToken` masked, because `"Token"` still
matches it — `NonSensitivePropertyNames.Add("RefreshToken")` is the way to unmask that one property.

To take full control instead, `Clear()` the list, or assign a new one — assignment replaces the
defaults, and `UseCommonSensitivePropertyNames()` puts them back:

```csharp
services.AddDataAuditing(options =>
{
    options.SensitivePropertyNames = ["NationalId"];
    options.UseCommonSensitivePropertyNames();   // keep the common secrets masked too
});
```

Or from `appsettings.json`, if you bind options from configuration — binding **adds to** the
defaults rather than replacing them:

```json
{
  "Auditing": {
    "SensitivePropertyNames": [ "NationalId", "BankAccountNumber" ]
  }
}
```

```csharp
services.AddDataAuditing(configuration.GetSection("Auditing"));
```

Matching is **by word**, case-insensitive, and applies across every audited entity. A property
name is split into words at case changes (`ApiKey` → api, key; `APIKey` → api, key), letter/digit
boundaries and the separators `_`, `-` and `.`; it is sensitive when some run of consecutive words,
joined, equals a configured entry with its separators removed. So `Password` masks `UserPassword`
and `password_hash`, `Token` masks `ResetToken`, `ApiKey` masks `StripeApiKey` and `APIKey`, and
`Secret` masks `client_secret` — while `Lessons` does not match `Ssn`, because whole words are
compared, not substrings. Set once, an entry protects every property containing that word, which
is useful for the credential shapes above precisely because they recur across many entities under
slightly different names.

Word matching over-masks some names (`TokenCount`, `PasswordChangedAt`). That is the safe
direction for an append-only table; `NonSensitivePropertyNames` exempts such names by **exact**
name (case-insensitive, empty by default). It overrides only the name convention: a property marked
`[AuditMasked]` or `IsAuditMasked()` stays masked regardless.

**b. Full omission by name**, for properties that should never be part of an audit snapshot at all
— not masked, simply absent:

```csharp
services.AddDataAuditing(options =>
{
    // A bare name applies to every entity type:
    options.IgnoredProperties.Add("InternalNotes");

    // An entity-qualified name applies to just one:
    options.IgnoredProperties.Add("UserAccount.ScratchPad");
});
```

`IgnoredProperties` is the configuration-based counterpart to `[AuditIgnore]`, the way
`SensitivePropertyNames` is the configuration-based counterpart to `[AuditMasked]` — same two
outcomes (omit entirely, or mask the value), reachable either by decorating the type or by
configuring the option, so a team can choose whichever fits: attributes when you own the type,
configuration when you do not, or when the list needs to change per deployment without a redeploy.

### Precedence, when more than one mechanism applies to the same property

1. Model configuration (`IsAuditIgnored()` / `IsAuditMasked()`) — the most specific, and the only
   route that reaches shadow properties.
2. Attributes (`[AuditIgnore]` / `[AuditMasked]`).
3. `SensitiveEntityProperties`, matched by declaring type (and its base types) — see
   "Framework secret columns" below. Not overridden by `NonSensitivePropertyNames`.
4. `SensitivePropertyNames`, matched by word — the defaults plus whatever you added, minus whatever
   you removed, except names listed in `NonSensitivePropertyNames`.
5. In `AuditCaptureMode.OptIn`, anything not explicitly marked `[Audited]` is omitted regardless of
   the above.

The same rules apply inside EF Core complex types (since 3.0.0): `[AuditMasked]`/`[AuditIgnore]` on
a complex type's members and the name lists are honoured there, and a whole complex property can be
masked or ignored by attribute or by name.

### Framework secret columns (masked by type, not by name)

Some frameworks keep secrets in columns whose names no convention can catch, and an application
using `IdentityDbContext` or `PersistKeysToDbContext` audits those tables by default in opt-out mode:

| Table | Column | Holds |
|---|---|---|
| `AspNetUserTokens` (`IdentityUserToken<TKey>`) | `Value` | Authenticator (TOTP) keys, recovery codes, stored external tokens |
| `DataProtectionKeys` (`DataProtectionKey`) | `Xml` | The Data Protection key ring that protects auth cookies and antiforgery tokens — unencrypted at rest unless a key encryptor is configured |

Anyone able to read an audit row holding these could bypass MFA or forge cookies, and an append-only
table cannot have the value removed afterwards. So `AuditOptions.SensitiveEntityProperties` is
pre-populated with `AuditingDefaults.FrameworkSensitiveProperties`, which masks both columns. The
rules are `"TypeName.PropertyName"` strings matched by name against the declaring type **and its
base types**, ignoring generic arity, so `ApplicationUserToken : IdentityUserToken<Guid>` is covered
too, and the package takes no dependency on Identity or Data Protection. The rows themselves are
still audited: who created a key or token, and when, stays visible.

```csharp
options.SensitiveEntityProperties.Add("MyApp.Data.ApiClient.SigningKeyPem");  // your own generic-named secrets
options.SensitiveEntityProperties.Clear();   // capture them after all (not recommended)
```

`SecurityStamp`, from the same Identity tables, is caught by the name list.

A property's primary key status overrides an *omit* outcome specifically — see §5. Full detail on
every mechanism, including shadow-property and owned-type handling, is in
[ARCHITECTURE.md, design question 9](ARCHITECTURE.md#q9-how-should-sensitive-properties-be-excluded).

---

## 3. Masking versus omitting

| | `Mask` (default) | `Omit` |
|---|---|---|
| The property name | Appears in the snapshot | Absent entirely |
| The value | Replaced with `AuditOptions.MaskText` (`"***"` by default) | Absent entirely |
| A change to it | Appears in `ChangedColumns`, values shown as `"***"` → `"***"` | Never appears in `ChangedColumns` |

Mask is the default because **the fact that a secret changed is itself security-relevant
information.** `SnapshotJson.StringOrNull(record.OldValues, "PasswordHash")` showing `"***"` on both
sides of a password change still lets an investigation answer "was the password rotated, and when" —
`Omit` cannot answer that question at all, because the property is not there to compare. Reach for
`Omit` (`AuditOptions.SensitiveBehavior = SensitiveValueBehavior.Omit`) only when even the *existence*
of the field must not be knowable from the audit trail — a property whose presence alone leaks
something (an internal feature-flag override on a specific account, say).

---

## 4. The requirements this satisfies, and how

| Requirement | How |
|---|---|
| Excluded properties never appear in `OldValues`/`NewValues` | Masking replaces the value before serialization; omission drops the property from the snapshot before it is built. Neither path can leak the raw value — see `EntitySnapshotBuilder.Build` and `AuditPlanCache.BuildProperties`. |
| Works for Added, Modified and Deleted | The same cached `AuditEntityPlan` — the same masked/omitted property list — drives every snapshot, regardless of which side of the change it is being read for. `SensitivePropertyTests.Exclusion_holds_for_Added_Modified_and_Deleted` proves all three directly, including the case that is easiest to get wrong: a deleted entry's key is captured before the entry detaches (see [PERSISTENCE.md](PERSISTENCE.md) §4), and that pre-detach capture is still masked. |
| Navigation properties are not serialized | `AuditEntityPlan` is built from `entityType.GetProperties()` — scalars and shadow properties only. Navigations are never enumerated, except owned references, which are walked explicitly and folded in as nested snapshots (`ARCHITECTURE.md` §8 Q8). Complex properties are part of the entity, not navigations, and are nested the same way. |
| No circular references, no full object graphs | A direct consequence of the point above: nothing about entity snapshotting ever follows a navigation property, so there is no graph to cycle through in the first place. `ConfigurationTests.Navigation_properties_are_never_serialized` asserts this for every property on a representative snapshot. |

---

## 5. Two boundaries worth knowing, not just trusting

**A primary key marked sensitive is masked in the snapshot, but not in `EntityId` /
`EntityKeyJson`.** Those two columns are read directly off the tracked entity, independent of the
redaction pipeline, because an audit record whose key is `"***"` cannot say which row it describes —
the entire point of the record is defeated. If a key property is also configured as sensitive, its
snapshot value is masked (consistent with everything else) but the real value still appears, in
clear text, in `EntityId` — and, when the key is too long for that column, in full in
`MetadataJson` as `fullEntityId` (see [PERSISTENCE.md §3](PERSISTENCE.md#values-longer-than-their-column)).
The same applies to identity values: an over-long `UserName` claim is kept in full as
`fullUserName`. **Do not use a genuine secret as a primary key** if that value must never
appear anywhere in the audit trail; use a separate surrogate key instead.
(`SensitivePropertyTests.A_primary_key_configured_as_sensitive_is_masked_in_the_snapshot_but_not_in_EntityId`
pins this down.)

**`IAuditMetadataEnricher` output is not passed through the redaction pipeline.** Enrichers write
directly into the `MetadataJson` bag; `SensitivePropertyNames`, `IgnoredProperties`, `[AuditIgnore]`
and `[AuditMasked]` all operate on the entity snapshot and have no visibility into what an enricher
adds. Write only non-sensitive, purpose-built context in an enricher — a request id, a feature flag
name, a job identifier — never a value pulled back off the entity being audited.
(`SensitivePropertyTests.Metadata_enrichers_are_not_passed_through_the_redaction_pipeline` documents
this so it cannot regress silently into looking like a guarantee it is not.)

---

## 6. Security implications of what an audit snapshot contains

An audit table is not a side effect of the application's data — it is a **second, append-only copy**
of a meaningful slice of it, and a design decision that treats it as an afterthought produces the
best-documented data breach in the building.

**It roughly doubles exposure by construction.** A `Modified` record holds both the before and the
after state. Over the lifetime of an entity, its audit history can contain more distinct values for
a field than the entity itself ever held at once — every value that field ever passed through, in
one place, forever (subject to whatever retention policy you set — see
[PERSISTENCE.md §9](PERSISTENCE.md#9-indexes)). A field a team correctly protects in the live table
often gets a weaker rule applied without anyone deciding that on purpose, simply because the audit
table was not built with the same threat model in mind.

**Anyone who can read `AuditEntries` can reconstruct history the live tables no longer show.** A
value that was corrected, overwritten, or soft-deleted from the business table days ago is still
sitting in an old `NewValues` snapshot. Read access to the audit table is not a lesser concern than
read access to the tables it audits — in an important sense it is a *greater* one, because it is a
single table that aggregates the history of every audited entity in the system. Grant `SELECT` on
`dbo.AuditEntries` under the same least-privilege discipline you would apply to the most sensitive
table it covers, not the least. [`sql/audit-immutability.sql`](sql/audit-immutability.sql) grants
`SELECT` to the `audit_writer` role as written; narrow that in production to whichever principals
genuinely need to read audit history, separately from whoever merely needs to write it.

**Masking and omission only cover what the redaction pipeline sees — the entity snapshot.** §5 names
the two places that guarantee does not reach: the key columns, by design, and enricher-supplied
metadata, because enrichers are arbitrary application code the package cannot inspect. Both are
correct and necessary limits, not bugs, but a team that assumes "the audit table is safe because we
configured `SensitivePropertyNames`" without knowing about them is trusting a guarantee that is
narrower than it sounds.

**`MaxValueLength` bounds size, not sensitivity.** A large but harmless blob and a large sensitive one
truncate identically; truncation is a storage safeguard (see [PERSISTENCE.md §1](PERSISTENCE.md#1-the-storage-model)),
not a redaction mechanism, and must not be relied on as one.

**Regulatory erasure and an append-only trail are in genuine tension.** GDPR's right to erasure and
similar regimes ask for a person's data to be deletable; an audit trail exists specifically to make
history impossible to quietly rewrite (see [PERSISTENCE.md §8](PERSISTENCE.md#8-immutability)). There
is no configuration flag in this package that resolves that tension, because it is a policy decision,
not a technical one. Three patterns, in increasing order of how completely they resolve it:

1. **Pseudonymise `UserId`** at write time for a user who requests erasure, so the *who* is
   forgotten while the *what changed* is retained. Requires a stable mapping the application manages,
   kept outside the audit table itself.
2. **Crypto-shred** sensitive snapshot values: encrypt them per-subject at write time, and destroy the
   key on erasure. The audit row survives, structurally, but its sensitive content becomes
   permanently unrecoverable. This is the strongest of the three, and the only one of them not
   covered by anything in this package today — it needs a value converter or an
   `IAuditMetadataEnricher`-adjacent hook that this package does not yet provide (see
   `docs/ARCHITECTURE.md`'s production-scope table).
3. **A documented, bounded retention window**, after which rows age out entirely (§9 of
   [PERSISTENCE.md](PERSISTENCE.md) covers partitioning and a retention job). This resolves the
   tension only for data old enough to have already left the window — it is a mitigation, not an
   answer, for anything more recent than that.

Whichever pattern you choose, choose it deliberately, document it, and keep it separate from ordinary
`SensitivePropertyNames` configuration: erasure is about a specific data subject's right, not about a
property name, and the two should not be solved with the same knob.

**Application logs are a smaller but real surface.** The interceptor logs a record *count* and a
correlation id on success or failure (`AuditSaveChangesInterceptor`'s `LogWritten`,
`LogFailedClosed`, `LogFailedOpen`) — never a captured value. The one place a value could still reach
a log is a database error message from the sink itself, if your provider happens to echo a parameter
value into its exception text; that is provider behaviour outside this package's control, and worth
checking specifically if your log sink is less trusted than your database.

---

## Summary: what to configure, and where

| You want to | Do this |
|---|---|
| Protect the common credential/token shapes | Nothing — masked by default. After `Clear()` or assigning a new list, `options.UseCommonSensitivePropertyNames();` |
| Unmask one property the word match over-masks | `options.NonSensitivePropertyNames.Add("TokenCount")` (exact name) |
| Stop a default word matching anywhere in your domain | `options.SensitivePropertyNames.Remove("Secret")` — another entry may still match (`Token` covers `RefreshToken`) |
| Protect a domain-specific field, everywhere it appears | `options.SensitivePropertyNames.Add("YourFieldName")` |
| Protect one field on one type you own | `[AuditMasked]` on the property |
| Protect one field on a type you do not own, or without touching the entity | `options.IgnoredProperties.Add("TypeName.FieldName")` or `builder.Property(e => e.Field).IsAuditMasked()` in `OnModelCreating` |
| Drop a field entirely rather than mask it | The `IgnoredProperties` / `[AuditIgnore]` / `IsAuditIgnored()` versions of the above |
| Exclude a whole noisy or irrelevant entity type | `[AuditIgnore]` on the class, `IsAuditIgnored()` in `OnModelCreating`, or `options.IgnoredEntities.Add("TypeName")` |
| Add non-sensitive context to a record | `IAuditMetadataEnricher` — but remember §5: nothing written there is redacted |
