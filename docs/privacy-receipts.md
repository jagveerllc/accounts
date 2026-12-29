# Verify an account deletion for Support

Use only with the private Administration service and its matching identity issuer.
`ProfileSupport:DeletionReceiptKey` optionally enables a read-only receipt endpoint.
Configure a dedicated random key of 32 to 64 bytes encoded as single-line Base64. It must
differ from ownership, reviewer, reporting and provider credentials. Match the private
Administration queue ID to `ProfileSupport:InstanceId`. Use that queue's special
`account-deletion` receipt source with this internal origin and key. Do not expose the
route at a public gateway. Require TLS, private ingress and redacted body and header logs.

The service accepts `POST /internal/privacy/v1/{instance}/account-deletion/status` with
`X-Processor-Key` and the verified case ID, original verification revision, authenticated
subject and receipt time. A response echoes only the instance, processor, case and revision, status and opaque
receipt. Unknown subjects, earlier deletions and outstanding issuer deletion remain pending.
A receipt requires the Accounts deletion event and a completed identity cleanup. The
normal signed-in process, including reauthentication, billing checks, ownership and
confirmation, remains the only user deletion flow here. A status request has no side effects.

Use the product deletion feeds, processor evidence and retention procedures to reconcile
other stores. Never treat a receipt as evidence of disposition of financial records, holds
or backup copies. Preserve the original receipt if you rotate the key.
