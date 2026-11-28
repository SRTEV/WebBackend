using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TransportApi.Models;

namespace TransportApi.Services
{
    public class CompetitionFinalizerBackgroundService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<CompetitionFinalizerBackgroundService> _logger;
        private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(5);

        public CompetitionFinalizerBackgroundService(
            IServiceProvider serviceProvider, 
            ILogger<CompetitionFinalizerBackgroundService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Background service for competition finalization started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ProcessCompetitionsAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in the background service for competition finalization.");
                }

                await Task.Delay(_checkInterval, stoppingToken);
            }
        }

        
        private static readonly int FinalizeWindowDays = 30;

        private async Task ProcessCompetitionsAsync()
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var currentDate = DateOnly.FromDateTime(DateTime.UtcNow);

            var activeCompetitions = await context.Competitions
                .Where(c => c.StartDate <= currentDate && c.EndDate >= currentDate)
                .Select(c => c.Id)
                .ToListAsync();

            foreach (var competitionId in activeCompetitions)
            {
                await UpdateRanksAndRewardsAsync(context, competitionId, finalize: false);
            }

          
            var oldestToFinalize = currentDate.AddDays(-FinalizeWindowDays);
            var endedCompetitions = await context.Competitions
                .Where(c => c.EndDate < currentDate && c.EndDate >= oldestToFinalize)
                .Select(c => c.Id)
                .ToListAsync();

            foreach (var competitionId in endedCompetitions)
            {
                await UpdateRanksAndRewardsAsync(context, competitionId, finalize: true);
            }
        }


        private async Task UpdateRanksAndRewardsAsync(AppDbContext context, int competitionId, bool finalize)
        {
            var results = await context.UsersResults
                .AsNoTracking()
                .Where(ur => ur.CompetitionId == competitionId)
                .Select(ur => new { ur.Id, ur.Score, ur.Rank, ur.RewardAmount, ur.PaymentId })
                .ToListAsync();

            if (results.Count == 0) return;

            var ranks = CompetitionRewards.ComputeRanks(results.Select(r => (r.Id, r.Score ?? 0)));

            var rewards = finalize
                ? await context.RewardTypes.AsNoTracking().Where(rt => rt.CompetitionId == competitionId).ToListAsync()
                : new List<RewardType>();

            int rewarded = 0;

            foreach (var result in results)
            {
                int rank = ranks[result.Id];

                if (result.Rank != rank)
                {
                    await context.UsersResults
                        .Where(ur => ur.Id == result.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(ur => ur.Rank, (int?)rank));
                }

                if (finalize && result.PaymentId == null && result.RewardAmount == 0)
                {
                    int amount = CompetitionRewards.InitialAmount(CompetitionRewards.RewardForRank(rewards, rank));
                    if (amount > 0)
                    {
                        rewarded += await context.UsersResults
                            .Where(ur => ur.Id == result.Id && ur.PaymentId == null && ur.RewardAmount == 0)
                            .ExecuteUpdateAsync(s => s.SetProperty(ur => ur.RewardAmount, amount));
                    }
                }
            }

            if (rewarded > 0)
            {
                _logger.LogInformation("Competition ID {CompetitionId} finalized: {Count} reward(s) granted.", competitionId, rewarded);
            }
        }
    }
}