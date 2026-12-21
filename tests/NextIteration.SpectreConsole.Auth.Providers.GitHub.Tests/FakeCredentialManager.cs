using NextIteration.SpectreConsole.Auth.Persistence;

namespace NextIteration.SpectreConsole.Auth.Providers.GitHub.Tests
{
    /// <summary>
    /// Minimal in-memory <see cref="ICredentialManager"/> double holding at
    /// most one account, <see cref="AccountId"/>, which is selected whenever
    /// <see cref="SelectedCredentialJson"/> is set. The read and replace members
    /// the authentication service uses are implemented; everything else throws
    /// so accidental reliance fails loudly rather than silently returning
    /// defaults.
    /// </summary>
    internal sealed class FakeCredentialManager : ICredentialManager
    {
        public string? SelectedCredentialJson { get; set; }

        /// <summary>
        /// The <c>providerName</c> the subject asked for. The real
        /// <see cref="ICredentialManager"/> keys its store by this, so a double
        /// that discards it satisfies the signature and not the contract.
        /// </summary>
        public string? RequestedProviderName { get; private set; }

        public Task<string?> GetSelectedCredentialAsync(string providerName, CancellationToken cancellationToken = default)
        {
            RequestedProviderName = providerName;
            return Task.FromResult(SelectedCredentialJson);
        }

        public const string AccountId = "8f4e2c1a-0000-4000-8000-000000000001";

        /// <summary>Payloads written through <see cref="ReplaceCredentialAsync"/>, in order.</summary>
        public List<string> Replacements { get; } = [];

        /// <summary>Runs after <see cref="ListCredentialsAsync"/>, to simulate a concurrent change.</summary>
        public Action? AfterList { get; set; }

        /// <summary>When set, <see cref="ReplaceCredentialAsync"/> throws it.</summary>
        public Exception? ReplaceFailure { get; set; }

        public Task<string?> GetCredentialByIdAsync(string providerName, string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(accountId == AccountId ? SelectedCredentialJson : null);

        public Task<IEnumerable<CredentialSummary>> ListCredentialsAsync(string providerName, CancellationToken cancellationToken = default)
        {
            IEnumerable<CredentialSummary> result = SelectedCredentialJson is null
                ? []
                : [new CredentialSummary
                {
                    AccountId = AccountId,
                    AccountName = "work",
                    ProviderName = providerName,
                    Environment = "GitHubCom",
                    CreatedAt = DateTime.UnixEpoch,
                    IsSelected = true,
                }];
            AfterList?.Invoke();
            return Task.FromResult(result);
        }

        public Task<bool> ReplaceCredentialAsync(string accountId, string credentialData, CancellationToken cancellationToken = default)
        {
            if (ReplaceFailure is not null)
            {
                throw ReplaceFailure;
            }

            if (accountId != AccountId || SelectedCredentialJson is null)
            {
                return Task.FromResult(false);
            }

            Replacements.Add(credentialData);
            SelectedCredentialJson = credentialData;
            return Task.FromResult(true);
        }

        public Task<string> AddCredentialAsync(string providerName, string accountName, string environment, string credentialData, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> SelectCredentialAsync(string accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IEnumerable<string>> GetProviderNamesAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<CredentialExport>> ExportCredentialsAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RestoreCredentialAsync(CredentialExport credential, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
