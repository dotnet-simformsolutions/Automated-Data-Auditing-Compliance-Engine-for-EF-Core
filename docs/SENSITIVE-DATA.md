# Sensitive-data protection

How `Simform.Data.Auditing` keeps secrets and sensitive business data out of the audit trail, how a
Simform application configures which properties that applies to, and what to weigh before deciding
what an audit snapshot should be allowed to contain in the first place.

---

## 1. The core rule: nothing is excluded by name unless you say so

`AuditOptions.SensitivePropertyNames` — the list of property names treated as sensitive — **defaults
to empty.** With zero configuration, the package captures every scalar property of every audited
entity, including one named `PasswordHash`.

This is a deliberate, load-bearing decision, not an oversight:

- A property named `Secret` on a type your application does not fully control might be a game's
  daily unlock code, not a credential. Masking it because of its name, with nobody having asked for
  that, silently removes data a team wanted audited — which is its own class of bug, and a much
  harder one to notice, because nothing errors and nothing logs; the data is just quietly gone.
- "The package protects sensitive data" is only a meaningful claim if *sensitive* is something your
  application defined. A built-in list that runs by default is really a guess about your domain, and
  a guess is not a security control — a control has to be something you can point to and say "yes,
  we decided that."

So masking by name is available, effective, and easy to turn on — it is simply never turned on for
you. Everything else in this document is about how you turn it on for the properties that matter in
your application.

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
services.AddSimformAuditing(options =>
{
    // The curated preset — Password, PasswordHash, RefreshToken, AccessToken, Secret, ApiKey and a
    // handful of closely related names — added explicitly, in one call:
    options.UseCommonSensitivePropertyNames();

    // Anything specific to your domain goes on top, by the same mechanism:
    options.SensitivePropertyNames.Add("NationalId");
    options.SensitivePropertyNames.Add("BankAccountNumber");
});
```

Or from `appsettings.json`, if you bind options from configuration:

```json
{
  "Auditing": {
    "SensitivePropertyNames": [
      "Password", "PasswordHash", "RefreshToken", "AccessToken", "Secret", "ApiKey", "NationalId"
    ]
  }
}
```

```csharp
services.AddSimformAuditing(configuration.GetSection("Auditing"));
```

Matching is case-insensitive and applies across every audited entity — set once, it protects a
property of that name wherever it appears, which is useful for the credential shapes above precisely
because they tend to recur across many entities (`UserAccount.PasswordHash`,
`ServiceCredential.PasswordHash`, and so on) without needing an attribute on each one.

**b. Full omission by name**, for properties that should never be part of an audit snapshot at all
— not masked, simply absent:

```csharp
services.AddSimformAuditing(options =>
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
3. `SensitivePropertyNames`, once you have configured it.
4. In `AuditCaptureMode.OptIn`, anything not explicitly marked `[Audited]` is omitted regardless of
   the above.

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
| Navigation properties are not serialized | `AuditEntityPlan` is built from `entityType.GetProperties()` — scalars and shadow properties only. Navigations are never enumerated, except owned references, which are walked explicitly and folded in as nested snapshots (`ARCHITECTURE.md` §8 Q8). |
| No circular references, no full object graphs | A direct consequence of the point above: nothing about entity snapshotting ever follows a navigation property, so there is no graph to cycle through in the first place. `ConfigurationTests.Navigation_properties_are_never_serialized` asserts this for every property on a representative snapshot. |

---

## 5. Two boundaries worth knowing, not just trusting

**A primary key marked sensitive is masked in the snapshot, but not in `EntityId` /
`EntityKeyJson`.** Those two columns are read directly off the tracked entity, independent of the
redaction pipeline, because an audit record whose key is `"***"` cannot say which row it describes —
the entire point of the record is defeated. If a key property is also configured as sensitive, its
snapshot value is masked (consistent with everything else) but the real value still appears, in
clear text, in `EntityId`. **Do not use a genuine secret as a primary key** if that value must never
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
   `IAuditMetadataEnricher`-adjacent hook that this POC does not yet provide (see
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
| Protect the common credential/token shapes | `options.UseCommonSensitivePropertyNames();` |
| Protect a domain-specific field, everywhere it appears | `options.SensitivePropertyNames.Add("YourFieldName")` |
| Protect one field on one type you own | `[AuditMasked]` on the property |
| Protect one field on a type you do not own, or without touching the entity | `options.IgnoredProperties.Add("TypeName.FieldName")` or `builder.Property(e => e.Field).IsAuditMasked()` in `OnModelCreating` |
| Drop a field entirely rather than mask it | The `IgnoredProperties` / `[AuditIgnore]` / `IsAuditIgnored()` versions of the above |
| Exclude a whole noisy or irrelevant entity type | `[AuditIgnore]` on the class, `IsAuditIgnored()` in `OnModelCreating`, or `options.IgnoredEntities.Add("TypeName")` |
| Add non-sensitive context to a record | `IAuditMetadataEnricher` — but remember §5: nothing written there is redacted |
