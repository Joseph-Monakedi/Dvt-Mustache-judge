import React, { useState, useEffect } from 'react';
import { useSearchParams, Link } from 'react-router-dom';
import { FaTrophy, FaCrown, FaMagnifyingGlass, FaXmark, FaArrowRight, FaHandHoldingHeart, FaLock } from 'react-icons/fa6';
import { HiSparkles } from 'react-icons/hi2';
import { GiMustache } from 'react-icons/gi';
import { apiUrl } from '../utils/api';
import { useAuth } from '../context/AuthContext';

const MUSTACHE_CATEGORIES = [
  'All',
  'The Larnie',
  'The French-Cut',
  'The Upper-Lip',
  'The Buffalo',
  'The Chops',
  'The Whale Tale',
  'Other'
];

const CREATIVE_MUSTACHE_CATEGORIES = [
  'All',
  'Paper & Origami',
  'Cotton Wool Cloud',
  'Wig & Faux Hair',
  'Cardboard Sculpt',
  'Drawn-on Classic',
  'Yarn & Knitted',
  'Pipe Cleaner Wizard',
  '3D Craft Prop',
  'Household Avant-Garde',
  'Other'
];

function PodiumSkeleton() {
  return (
    <div className="podium-skeleton-section fade-in">
      {/* 2nd Place (Silver) */}
      <div className="podium-skeleton-card">
        <div className="skeleton-shimmer podium-skeleton-rank"></div>
        <div className="skeleton-shimmer podium-skeleton-avatar"></div>
        <div className="skeleton-shimmer podium-skeleton-score"></div>
        <div className="skeleton-shimmer podium-skeleton-name"></div>
        <div className="skeleton-shimmer podium-skeleton-title"></div>
        <div className="skeleton-shimmer podium-skeleton-badge"></div>
        <div className="skeleton-shimmer podium-skeleton-pedestal"></div>
      </div>
      {/* 1st Place (Gold) */}
      <div className="podium-skeleton-card gold-skeleton">
        <div className="skeleton-shimmer podium-skeleton-rank"></div>
        <div className="skeleton-shimmer podium-skeleton-avatar"></div>
        <div className="skeleton-shimmer podium-skeleton-score"></div>
        <div className="skeleton-shimmer podium-skeleton-name"></div>
        <div className="skeleton-shimmer podium-skeleton-title"></div>
        <div className="skeleton-shimmer podium-skeleton-badge"></div>
        <div className="skeleton-shimmer podium-skeleton-pedestal"></div>
      </div>
      {/* 3rd Place (Bronze) */}
      <div className="podium-skeleton-card">
        <div className="skeleton-shimmer podium-skeleton-rank"></div>
        <div className="skeleton-shimmer podium-skeleton-avatar"></div>
        <div className="skeleton-shimmer podium-skeleton-score"></div>
        <div className="skeleton-shimmer podium-skeleton-name"></div>
        <div className="skeleton-shimmer podium-skeleton-title"></div>
        <div className="skeleton-shimmer podium-skeleton-badge"></div>
        <div className="skeleton-shimmer podium-skeleton-pedestal"></div>
      </div>
    </div>
  );
}

function TableSkeleton() {
  const rows = [1, 2, 3, 4, 5, 6];
  return (
    <div className="table-skeleton-container fade-in">
      <div className="desktop-only" style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
        {rows.map(i => (
          <div key={i} className="table-skeleton-row">
            <div className="skeleton-shimmer" style={{ width: '34px', height: '24px', borderRadius: '12px' }}></div>
            <div className="table-skeleton-contestant">
              <div className="skeleton-shimmer table-skeleton-avatar"></div>
              <div className="table-skeleton-names">
                <div className="skeleton-shimmer" style={{ width: '140px', height: '16px', borderRadius: '4px' }}></div>
                <div className="skeleton-shimmer" style={{ width: '90px', height: '12px', borderRadius: '4px' }}></div>
              </div>
            </div>
            <div className="skeleton-shimmer" style={{ width: '100px', height: '16px', borderRadius: '4px' }}></div>
            <div className="skeleton-shimmer" style={{ width: '90px', height: '22px', borderRadius: '12px' }}></div>
            <div className="skeleton-shimmer" style={{ width: '110px', height: '14px', borderRadius: '4px' }}></div>
            <div className="skeleton-shimmer" style={{ width: '48px', height: '26px', borderRadius: '14px' }}></div>
            <div className="skeleton-shimmer" style={{ width: '70px', height: '28px', borderRadius: '6px' }}></div>
          </div>
        ))}
      </div>
      <div className="mobile-skeleton-cards mobile-only">
        {rows.slice(0, 4).map(i => (
          <div key={i} className="mobile-skeleton-card">
            <div className="mobile-skeleton-top">
              <div className="skeleton-shimmer" style={{ width: '40px', height: '22px', borderRadius: '12px' }}></div>
              <div className="skeleton-shimmer" style={{ width: '80px', height: '14px', borderRadius: '4px' }}></div>
              <div className="skeleton-shimmer" style={{ width: '36px', height: '24px', borderRadius: '12px' }}></div>
            </div>
            <div className="mobile-skeleton-body">
              <div className="skeleton-shimmer" style={{ width: '48px', height: '48px', borderRadius: '50%' }}></div>
              <div style={{ display: 'flex', flexDirection: 'column', gap: '6px', flex: 1 }}>
                <div className="skeleton-shimmer" style={{ width: '70%', height: '16px', borderRadius: '4px' }}></div>
                <div className="skeleton-shimmer" style={{ width: '50%', height: '12px', borderRadius: '4px' }}></div>
              </div>
            </div>
          </div>
        ))}
      </div>
    </div>
  );
}

export default function Leaderboard({ onSelectEntry, onGoToBooth, submissionsLocked = true }) {
  const { logoSrc } = useAuth();
  const [searchParams, setSearchParams] = useSearchParams();
  const [entries, setEntries] = useState([]);
  const [totalEntries, setTotalEntries] = useState(null);
  const [mustacheCount, setMustacheCount] = useState(null);
  const [creativeCount, setCreativeCount] = useState(null);
  const [totalFundsRaised, setTotalFundsRaised] = useState(null);
  const [isLocked, setIsLocked] = useState(submissionsLocked);
  const [division, setDivision] = useState(() => {
    const d = searchParams.get('division');
    return (d && (d.toLowerCase().includes('creative') || d.toLowerCase().includes('hair'))) ? 'creative' : 'mustache';
  });
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState(null);
  const [selectedCategory, setSelectedCategory] = useState(() => searchParams.get('category') || 'All');
  const [searchQuery, setSearchQuery] = useState('');
  const [lastUpdated, setLastUpdated] = useState(() => new Date());

  useEffect(() => {
    const divParam = searchParams.get('division');
    if (divParam) {
      const isDivCreative = divParam.toLowerCase().includes('creative') || divParam.toLowerCase().includes('hair');
      const targetDiv = isDivCreative ? 'creative' : 'mustache';
      if (targetDiv !== division) {
        setDivision(targetDiv);
        setSelectedCategory('All');
      }
    }
    const catParam = searchParams.get('category');
    if (catParam && catParam !== selectedCategory) {
      setSelectedCategory(catParam);
    }
  }, [searchParams, division]);

  const isCreative = division === 'creative' || division === 'creativemustache' || division === 'crazyhair';
  const categories = isCreative ? CREATIVE_MUSTACHE_CATEGORIES : MUSTACHE_CATEGORIES;

  const fetchLeaderboard = async () => {
    try {
      const url = selectedCategory === 'All' 
        ? `/api/mustache/leaderboard?limit=100&division=${division}`
        : `/api/mustache/leaderboard?limit=100&division=${division}&category=${encodeURIComponent(selectedCategory)}`;

      const res = await fetch(apiUrl(url));
      if (!res.ok) {
        throw new Error(`Server returned ${res.status}`);
      }
      const data = await res.json();
      setEntries(data.entries || []);
      setTotalEntries(data.totalEntries || 0);
      setMustacheCount(data.mustacheEntriesCount ?? data.championshipEntriesCount ?? 0);
      setCreativeCount(data.creativeMustacheEntriesCount ?? data.crazyHairEntriesCount ?? 0);
      setTotalFundsRaised(Number(data.totalFundsRaisedZar ?? 0));
      if (typeof data.submissionsLocked === 'boolean') {
        setIsLocked(data.submissionsLocked);
      }
      setLastUpdated(new Date());
      setError(null);
    } catch (err) {
      console.warn('Leaderboard fetch error:', err);
      setError('Could not refresh leaderboard. Reconnecting...');
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    setLoading(true);
    fetchLeaderboard();
  }, [selectedCategory, division]);

  useEffect(() => {
    let lastFetchTime = Date.now();

    const interval = setInterval(() => {
      if (document.visibilityState === 'visible') {
        lastFetchTime = Date.now();
        fetchLeaderboard();
      }
    }, 30000);

    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible' && Date.now() - lastFetchTime >= 15000) {
        lastFetchTime = Date.now();
        fetchLeaderboard();
      }
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);

    return () => {
      clearInterval(interval);
      document.removeEventListener('visibilitychange', handleVisibilityChange);
    };
  }, [selectedCategory, division]);

  const filteredEntries = entries.filter(e => {
    if (!searchQuery.trim()) return true;
    const q = searchQuery.toLowerCase();
    return (
      (e.contestantName && e.contestantName.toLowerCase().includes(q)) ||
      (e.mustacheTitle && e.mustacheTitle.toLowerCase().includes(q)) ||
      (e.styleCategory && e.styleCategory.toLowerCase().includes(q))
    );
  });

  const topThree = entries.slice(0, 3);

  return (
    <div className="leaderboard-container fade-in">
      {/* Top Ambient Loading Bar during Background Refresh */}
      {loading && entries.length > 0 && <div className="global-loading-bar" />}

      {/* Movember Ended — Winners Locked In Banner */}
      {isLocked && (
        <div className="dvt-summary-box mb-5 p-4 sm:px-6 sm:py-5 rounded-2xl bg-gradient-to-r from-amber-500/15 via-[#0e1525] to-[#007FBA]/20 border border-amber-400/50 shadow-[0_0_30px_rgba(234,179,8,0.14)] backdrop-blur-md">
          <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
            <div className="flex items-start sm:items-center gap-3.5">
              <div className="w-12 h-12 rounded-2xl bg-amber-500/15 border border-amber-400/40 flex items-center justify-center shrink-0 shadow-inner">
                <FaTrophy className="text-amber-400 text-2xl drop-shadow-[0_0_8px_rgba(251,191,36,0.45)]" />
              </div>
              <div>
                <div className="flex flex-wrap items-center gap-2">
                  <span className="inline-flex items-center gap-1.5 text-[11px] font-extrabold uppercase tracking-widest px-2.5 py-0.5 rounded-full bg-amber-500/20 text-amber-300 border border-amber-400/40">
                    <FaLock className="text-[10px]" /> Official Final Standings
                  </span>
                  <span className="text-[11px] font-bold uppercase tracking-widest text-cyan-300">
                    Movember 2026 Complete
                  </span>
                </div>
                <h2 className="text-base sm:text-lg font-bold text-white mt-1">
                  November Is Over — Winners Are Officially Locked In!
                </h2>
                <p className="text-xs text-slate-300 mt-0.5 leading-relaxed">
                  New entries to both the <strong>Movember Mustache Challenge</strong> and <strong>Creative Mustache Challenge</strong> leaderboards are now closed. Congratulations to our 2026 champions and thank you to everyone who supported Prostate Cancer Awareness &amp; Research!
                </p>
              </div>
            </div>
          </div>
        </div>
      )}

      {/* Total Funds Raised Hero Banner at the Top of the Home Page */}
      <div className="dvt-summary-box mb-5 p-4 sm:px-6 sm:py-5 rounded-2xl bg-gradient-to-r from-emerald-950/60 via-[#0b1726] to-cyan-950/60 border border-emerald-500/40 shadow-[0_0_30px_rgba(16,185,129,0.12)] backdrop-blur-md">
        <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-4">
          <div className="flex items-center gap-3.5">
            <div className="w-12 h-12 sm:w-14 sm:h-14 rounded-2xl bg-emerald-500/15 border border-emerald-400/40 flex items-center justify-center shrink-0 shadow-inner">
              <FaHandHoldingHeart className="text-emerald-400 text-2xl sm:text-3xl drop-shadow-[0_0_8px_rgba(52,211,153,0.4)]" />
            </div>
            <div>
              <div className="flex items-center gap-2">
                <span className="inline-block w-2 h-2 rounded-full bg-emerald-400 animate-pulse" />
                <span className="text-[11px] sm:text-xs font-extrabold uppercase tracking-widest text-emerald-300">
                  DVT Movember 2026 Charity Drive
                </span>
              </div>
              <h2 className="text-base sm:text-lg font-bold text-white mt-0.5">
                Total Funds Raised for Prostate Cancer Awareness &amp; Research
              </h2>
              <p className="text-xs text-slate-300 mt-0.5">
                Every contribution supports men&apos;s health initiatives. Donate any amount — R100+ unlocks R1,000 Grand Prize eligibility!
              </p>
            </div>
          </div>

          <div className="flex flex-col sm:items-end justify-center px-4 py-2.5 rounded-xl bg-[#060d17]/90 border border-emerald-400/30 shrink-0 min-w-[170px]">
            <span className="text-[10px] font-bold uppercase tracking-widest text-slate-400">
              Total Raised So Far
            </span>
            {totalFundsRaised === null ? (
              <div className="flex items-center gap-2 mt-1">
                <span className="skeleton-shimmer inline-block h-8 w-28 rounded-lg" />
              </div>
            ) : (
              <span className="text-2xl sm:text-3xl font-black text-emerald-400 tracking-tight font-mono drop-shadow-[0_0_12px_rgba(52,211,153,0.3)]">
                R {totalFundsRaised.toLocaleString('en-ZA', { minimumFractionDigits: 0, maximumFractionDigits: 2 })}
              </span>
            )}
          </div>
        </div>
      </div>

      {/* Grand Prize & Prostate Cancer Awareness Donation Banner */}
      <div className="dvt-summary-box mb-8 p-5 sm:p-6 rounded-2xl bg-gradient-to-r from-[#007FBA]/20 via-[#0b1320] to-purple-950/30 border border-cyan-500/40 shadow-2xl backdrop-blur-md">
        <div className="flex flex-col lg:flex-row lg:items-center justify-between gap-5">
          <div className="flex items-start gap-4">
            <img src={logoSrc} alt="DVT" className="w-14 h-14 sm:w-16 sm:h-16 object-contain shrink-0 mt-1 drop-shadow-[0_0_12px_rgba(0,180,216,0.5)]" />
            <div className="space-y-2">
              <div className="flex flex-wrap items-center gap-2">
                <span className="inline-flex items-center gap-1.5 text-xs font-black px-3 py-1 rounded-full bg-amber-500/20 text-amber-300 border border-amber-500/50 shadow-sm">
                  🏆 GRAND PRIZES: R1,000 Takealot Vouchers
                </span>
                <span className="inline-flex items-center gap-1.5 text-xs font-bold px-3 py-1 rounded-full bg-cyan-500/15 text-cyan-300 border border-cyan-500/40">
                  🎗️ Prostate Cancer Awareness & Research
                </span>
              </div>
              <h2 className="text-lg sm:text-xl font-bold text-white tracking-tight">
                Two Challenges. Free Registration. R1,000 Grand Prizes!
              </h2>
              <p className="text-xs sm:text-sm text-slate-300 max-w-3xl leading-relaxed">
                Anyone can enter and climb the leaderboard for free! The competition is split into two tracks: the <strong>Movember Mustache Challenge</strong> (for natural mustache growers) and <strong>The Creative Mustache Challenge</strong> (women can participate too by taking part in the creative challenge — crafting DIY staches from wigs, paper, cotton, drawings, props, etc.). 
                Both tracks offer a grand prize of a <strong>R1,000 Takealot Voucher</strong> to eligible participants who have donated a minimum of <strong>R100</strong>.
              </p>
            </div>
          </div>
          <div className="dvt-payment-instructions-card shrink-0 rounded-2xl shadow-2xl min-w-[270px]">
            <div className="dvt-payment-instructions-inner p-4 text-xs space-y-1.5 text-slate-300">
              <div className="font-bold text-cyan-300 flex items-center justify-between text-sm border-b border-white/10 pb-1.5">
                <span>🏦 Direct EFT Donation:</span>
                <span className="text-[10px] font-black tracking-wider uppercase px-2 py-0.5 rounded-full bg-cyan-500/20 text-cyan-300 border border-cyan-500/40">FNB</span>
              </div>
              <div className="flex justify-between pt-0.5"><span className="text-slate-400">Bank:</span> <strong className="text-white">FNB</strong></div>
              <div className="flex justify-between"><span className="text-slate-400">Account:</span> <strong className="text-cyan-300 font-mono tracking-wider">625 3333 8621</strong></div>
              <div className="flex justify-between"><span className="text-slate-400">Name:</span> <span className="text-white">Rosemary Allen</span></div>
              <div className="flex justify-between"><span className="text-slate-400">Branch:</span> <span className="text-white font-mono">254 005</span></div>
              <div className="flex justify-between"><span className="text-slate-400">Type:</span> <span className="text-slate-200">Cheque Account</span></div>
              <div className="text-[11px] text-slate-300 pt-1.5 border-t border-white/10">
                Send POP to: <a href="mailto:marketing@dvtsoftware.com?subject=DVT%20Movember%20Donation%20Proof%20of%20Payment" className="text-cyan-400 hover:underline font-mono font-bold">marketing@dvtsoftware.com</a>
              </div>
              <div className="text-[10px] text-amber-300 font-semibold pt-0.5">
                * Min R100 donation to qualify for R1,000 Grand Prize
              </div>
            </div>
          </div>
        </div>
      </div>

      {/* Header Banner */}
      <div className="leaderboard-header">
        <div>
          <p className="dvt-section-tag">
            {isCreative ? 'DVT MOVEMBER 2026 · CREATIVE TRACK' : 'DVT MOVEMBER 2026 · OFFICIAL STANDINGS'}
          </p>
          <h1 className="leaderboard-title dvt-gradient-title">
            {isCreative ? (
              <>Creative Mustache Challenge <HiSparkles className="title-trophy-icon text-purple-400" /></>
            ) : (
              <>DVT Movember Mustache Challenge <GiMustache className="title-trophy-icon text-cyan-400" /></>
            )}
          </h1>
          <p className="leaderboard-subtitle">
            {isCreative 
              ? 'Women can participate too by taking part in the creative challenge! Craft faux, DIY, and artistic mustaches from paper, cotton, wigs, drawings & surprise props. Grand Prize: R1,000 Takealot Voucher for eligible donors.'
              : 'Live bristle standings for genuine, real-life human mustaches across all DVT squads. Grand Prize: R1,000 Takealot Voucher for eligible donors.'}
          </p>
        </div>

        <div className="live-status-pill">
          {isLocked ? (
            <FaLock className="text-amber-400 text-xs shrink-0" />
          ) : (
            <span className="live-dot"></span>
          )}
          <span className="live-text">
            {loading && entries.length === 0 ? (
              <span className="bg-refreshing-pill"><span className="bg-refreshing-dot"></span> Loading Standings...</span>
            ) : loading && entries.length > 0 ? (
              <span className="bg-refreshing-pill"><span className="bg-refreshing-dot"></span> Syncing Standings...</span>
            ) : isLocked ? (
              `FINAL STANDINGS • WINNERS LOCKED IN • ${totalEntries ?? 0} in Challenge`
            ) : (
              `LIVE • ${totalEntries ?? 0} in Challenge • Refreshed ${lastUpdated.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}`
            )}
          </span>
        </div>
      </div>

      {/* Division Switch Tabs */}
      <div className="division-switch-tabs">
        <button
          type="button"
          className={`division-tab ${!isCreative ? 'active' : ''}`}
          onClick={() => {
            setDivision('mustache');
            setSelectedCategory('All');
            setSearchParams({ division: 'mustache' });
          }}
        >
          <GiMustache className="tab-icon text-cyan-400" />
          <span>Mustache Challenge</span>
          {mustacheCount === null ? (
            <span className="skeleton-shimmer inline-block w-8 h-4 rounded-full ml-1 align-middle" />
          ) : (
            <span>({mustacheCount})</span>
          )}
        </button>
        <button
          type="button"
          className={`division-tab ${isCreative ? 'active' : ''}`}
          onClick={() => {
            setDivision('creative');
            setSelectedCategory('All');
            setSearchParams({ division: 'creative' });
          }}
        >
          <HiSparkles className="tab-icon text-purple-400" />
          <span>Creative Mustache Challenge</span>
          {creativeCount === null ? (
            <span className="skeleton-shimmer inline-block w-8 h-4 rounded-full ml-1 align-middle" />
          ) : (
            <span>({creativeCount})</span>
          )}
        </button>
      </div>

      {error && (
        <div className="leaderboard-error-banner">
          <span>{error}</span>
        </div>
      )}

      {/* Top 3 Podium or Loading Skeleton */}
      {selectedCategory === 'All' && !searchQuery.trim() && (
        loading && entries.length === 0 ? (
          <PodiumSkeleton />
        ) : topThree.length >= 3 ? (
          <div className="podium-section">
            {/* 2nd Place (Silver) */}
            <div 
              className="podium-card silver-card"
              onClick={() => onSelectEntry(topThree[1])}
            >
              <div className="podium-rank-badge silver-badge">2</div>
              <div className="podium-avatar-wrapper">
                <img 
                  src={topThree[1].thumbnailUrl || topThree[1].imageUrl} 
                  alt={topThree[1].contestantName} 
                  className="podium-avatar" 
                />
              </div>
              <div className="podium-score silver-score">{topThree[1].overallScore}</div>
              <h3 className="podium-name">{topThree[1].contestantName}</h3>
              <div className="podium-title">"{topThree[1].mustacheTitle}"</div>
              
              <div className="my-1.5">
                {topThree[1].isPrizeEligible ? (
                  <span className="inline-flex items-center gap-1 text-[10px] font-bold px-2 py-0.5 rounded-full bg-emerald-500/20 text-emerald-300 border border-emerald-500/40">
                    🏆 R1,000 Eligible (Donated)
                  </span>
                ) : (
                  <span className="inline-flex items-center gap-1 text-[10px] font-medium px-2 py-0.5 rounded-full bg-slate-800 text-slate-400 border border-white/10">
                    🎗️ Community Entry
                  </span>
                )}
              </div>

              <div className="podium-badge-tag">{topThree[1].verdictBadge}</div>
              <div className="podium-pedestal silver-pedestal">2ND PLACE</div>
            </div>

            {/* 1st Place (Gold Champion) */}
            <div 
              className="podium-card gold-card"
              onClick={() => onSelectEntry(topThree[0])}
            >
              <FaCrown className="crown-icon" />
              <div className="podium-rank-badge gold-badge">1</div>
              <div className="podium-avatar-wrapper gold-avatar-border">
                <img 
                  src={topThree[0].thumbnailUrl || topThree[0].imageUrl} 
                  alt={topThree[0].contestantName} 
                  className="podium-avatar" 
                />
              </div>
              <div className="podium-score gold-score">
                {topThree[0].overallScore}
              </div>
              <h3 className="podium-name gold-text">{topThree[0].contestantName}</h3>
              <div className="podium-title">"{topThree[0].mustacheTitle}"</div>
              
              <div className="my-1.5">
                {topThree[0].isPrizeEligible ? (
                  <span className="inline-flex items-center gap-1 text-[11px] font-black px-2.5 py-0.5 rounded-full bg-emerald-500/25 text-emerald-300 border border-emerald-500/50 shadow-md">
                    🏆 R1,000 Grand Prize Eligible
                  </span>
                ) : (
                  <span className="inline-flex items-center gap-1 text-[10px] font-medium px-2 py-0.5 rounded-full bg-slate-800 text-slate-400 border border-white/10">
                    🎗️ Community Leader
                  </span>
                )}
              </div>

              <div className="podium-badge-tag gold-tag">
                {topThree[0].verdictBadge}
              </div>
              <div className="podium-pedestal gold-pedestal">
                {isCreative ? 'CREATIVE MUSTACHE CHAMPION' : 'MUSTACHE CHAMPION'}
              </div>
            </div>

            {/* 3rd Place (Bronze) */}
            <div 
              className="podium-card bronze-card"
              onClick={() => onSelectEntry(topThree[2])}
            >
              <div className="podium-rank-badge bronze-badge">3</div>
              <div className="podium-avatar-wrapper">
                <img 
                  src={topThree[2].thumbnailUrl || topThree[2].imageUrl} 
                  alt={topThree[2].contestantName} 
                  className="podium-avatar" 
                />
              </div>
              <div className="podium-score bronze-score">{topThree[2].overallScore}</div>
              <h3 className="podium-name">{topThree[2].contestantName}</h3>
              <div className="podium-title">"{topThree[2].mustacheTitle}"</div>
              
              <div className="my-1.5">
                {topThree[2].isPrizeEligible ? (
                  <span className="inline-flex items-center gap-1 text-[10px] font-bold px-2 py-0.5 rounded-full bg-emerald-500/20 text-emerald-300 border border-emerald-500/40">
                    🏆 R1,000 Eligible (Donated)
                  </span>
                ) : (
                  <span className="inline-flex items-center gap-1 text-[10px] font-medium px-2 py-0.5 rounded-full bg-slate-800 text-slate-400 border border-white/10">
                    🎗️ Community Entry
                  </span>
                )}
              </div>

              <div className="podium-badge-tag">{topThree[2].verdictBadge}</div>
              <div className="podium-pedestal bronze-pedestal">3RD PLACE</div>
            </div>
          </div>
        ) : null
      )}

      {/* Filter and Search Bar */}
      <div className="leaderboard-controls">
        <div className="category-chips">
          {categories.map(cat => (
            <button
              key={cat}
              type="button"
              className={`chip-btn ${selectedCategory === cat ? 'active' : ''}`}
              onClick={() => setSelectedCategory(cat)}
            >
              {cat}
            </button>
          ))}
          <Link
            to="/style-guide"
            className="chip-btn style-guide-chip"
            title="Explore the Movember Moustache Style Guide"
          >
            <GiMustache className="chip-guide-icon" />
            <span>📖 Style Guide</span>
          </Link>
        </div>

        <div className="search-bar">
          <FaMagnifyingGlass className="search-icon" />
          <input
            type="text"
            className="search-input"
            placeholder="Search contestant or style..."
            value={searchQuery}
            onChange={e => setSearchQuery(e.target.value)}
          />
          {searchQuery && (
            <button className="clear-search" onClick={() => setSearchQuery('')}>
              <FaXmark />
            </button>
          )}
        </div>
      </div>

      {/* Standings Table / List */}
      <div className="standings-card">
        {loading && entries.length === 0 ? (
          <TableSkeleton />
        ) : filteredEntries.length === 0 ? (
          <div className="empty-state">
            {isCreative ? <HiSparkles className="empty-icon text-purple-400" /> : <GiMustache className="empty-icon text-cyan-400" />}
            <h3>No entries in this challenge yet</h3>
            <p>
              {isLocked
                ? 'Movember 2026 has ended and no entries match this filter.'
                : isCreative 
                  ? 'Be the first to craft and showcase your creative mustache!'
                  : 'No mustache contestant records match this filter yet.'}
            </p>
            {!isLocked && (
              <button className="action-btn" onClick={() => onGoToBooth && onGoToBooth(isCreative ? 'creative' : 'mustache')}>
                {isCreative ? 'Enter Creative Mustache Challenge' : 'Judge Your Mustache Now'}
              </button>
            )}
          </div>
        ) : (
          <>
            {/* Desktop Table View */}
            <div className="standings-table-wrapper desktop-only">
              <table className="standings-table">
                <thead>
                  <tr>
                    <th>Rank</th>
                    <th>Contestant</th>
                    <th>Style Archetype</th>
                    <th>Prize Eligibility</th>
                    <th>{isCreative ? 'Scores (Craft / Innov / Humor)' : 'Scores (D / S / Sw)'}</th>
                    <th>Overall</th>
                    <th>Action</th>
                  </tr>
                </thead>
                <tbody>
                  {filteredEntries.map(entry => (
                    <tr 
                      key={entry.id} 
                      className="standings-row"
                      onClick={() => onSelectEntry(entry)}
                    >
                      <td className="rank-col">
                        <span className={`rank-pill ${entry.rank <= 3 ? `rank-${entry.rank}` : 'rank-other'}`}>
                          #{entry.rank}
                        </span>
                      </td>
                      <td className="contestant-col">
                        <div className="contestant-cell">
                          <img 
                            src={entry.thumbnailUrl || entry.imageUrl} 
                            alt={entry.contestantName} 
                            className="table-avatar"
                          />
                          <div>
                            <div className="table-contestant-name">{entry.contestantName}</div>
                            <div className="table-stache-title">"{entry.mustacheTitle}"</div>
                          </div>
                        </div>
                      </td>
                      <td className="category-col">
                        <span className="style-tag">{entry.styleCategory}</span>
                      </td>
                      <td className="prize-col">
                        {entry.isPrizeEligible ? (
                          <span className="inline-flex items-center gap-1.5 text-xs font-bold px-2.5 py-1 rounded-full bg-emerald-500/20 text-emerald-300 border border-emerald-500/40 shadow-sm" title="Donated R100+ • Eligible for R1,000 Takealot Voucher">
                            <FaTrophy className="text-amber-400 text-xs" /> R1,000 Eligible
                          </span>
                        ) : (
                          <span className="inline-flex items-center gap-1.5 text-xs font-medium px-2.5 py-1 rounded-full bg-slate-800/80 text-slate-400 border border-white/10" title="Community Entry • Donate R100+ via marketing to become eligible for R1,000 voucher">
                            🎗️ Community
                          </span>
                        )}
                      </td>
                      <td className="breakdown-col">
                        {isCreative ? (
                          <div className="subscores-compact">
                            <span title="Craftsmanship & Texture">Craft: {entry.densityScore}</span>
                            <span>•</span>
                            <span title="Design & Innovation">Innov: {entry.symmetryScore}</span>
                            <span>•</span>
                            <span title="Audacity & Humor">Humor: {entry.swaggerScore}</span>
                          </div>
                        ) : (
                          <div className="subscores-compact">
                            <span title="Density">D: {entry.densityScore}</span>
                            <span>•</span>
                            <span title="Symmetry">S: {entry.symmetryScore}</span>
                            <span>•</span>
                            <span title="Swagger">Sw: {entry.swaggerScore}</span>
                          </div>
                        )}
                      </td>
                      <td className="overall-col">
                        <div className={`score-badge ${entry.overallScore === 0 ? 'score-zero' : entry.overallScore >= 90 ? 'score-gold' : entry.overallScore >= 80 ? 'score-cyan' : 'score-standard'}`}>
                          {entry.overallScore}
                        </div>
                      </td>
                      <td className="action-col">
                        <button 
                          type="button" 
                          className="table-view-btn"
                          onClick={(e) => {
                            e.stopPropagation();
                            onSelectEntry(entry);
                          }}
                        >
                          Inspect <FaArrowRight className="btn-icon" />
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>

            {/* Mobile Card List View */}
            <div className="standings-mobile-cards mobile-only">
              {filteredEntries.map(entry => (
                <div 
                  key={entry.id} 
                  className="mobile-entry-card"
                  onClick={() => onSelectEntry(entry)}
                  role="button"
                  tabIndex={0}
                >
                  <div className="mobile-card-top">
                    <div className="flex items-center gap-2">
                      <span className={`rank-pill ${entry.rank <= 3 ? `rank-${entry.rank}` : 'rank-other'}`}>
                        #{entry.rank}
                      </span>
                      {entry.isPrizeEligible ? (
                        <span className="text-[10px] font-bold px-2 py-0.5 rounded-full bg-emerald-500/20 text-emerald-300 border border-emerald-500/40">
                          🏆 Eligible
                        </span>
                      ) : (
                        <span className="text-[10px] font-medium px-2 py-0.5 rounded-full bg-slate-800 text-slate-400 border border-white/10">
                          🎗️ Community
                        </span>
                      )}
                    </div>
                    <div className={`score-badge ${entry.overallScore === 0 ? 'score-zero' : entry.overallScore >= 90 ? 'score-gold' : entry.overallScore >= 80 ? 'score-cyan' : 'score-standard'}`}>
                      {entry.overallScore}
                    </div>
                  </div>

                  <div className="mobile-card-main">
                    <img 
                      src={entry.thumbnailUrl || entry.imageUrl} 
                      alt={entry.contestantName} 
                      className="mobile-card-avatar"
                    />
                    <div className="mobile-card-details">
                      <div className="mobile-card-name">{entry.contestantName}</div>
                      <div className="mobile-card-title">"{entry.mustacheTitle}"</div>
                      <div className="mobile-card-tags">
                        <span className="style-tag">{entry.styleCategory}</span>
                      </div>
                      <div className="mobile-subscores-wrap">
                        {isCreative ? (
                          <span className="mobile-subscores-text">
                            Craft: {entry.densityScore} • Innov: {entry.symmetryScore} • Humor: {entry.swaggerScore}
                          </span>
                        ) : (
                          <span className="mobile-subscores-text">
                            D: {entry.densityScore} • S: {entry.symmetryScore} • Sw: {entry.swaggerScore}
                          </span>
                        )}
                      </div>
                    </div>
                    <div className="mobile-card-arrow">
                      <FaArrowRight />
                    </div>
                  </div>
                </div>
              ))}
            </div>
          </>
        )}
      </div>
    </div>
  );
}
