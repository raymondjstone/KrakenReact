import { useState } from 'react';
import { formatPrice } from '../utils/formatters';
import { reportError, errorMessage } from '../api/apiClient';

export default function TickerCard({ data, selected, onClick, onRemove, onOrder, onPredict, tempPinned }) {
  const [predicting, setPredicting] = useState(false);
  const change = data.closePriceMovement ?? 0;
  const isPositive = change >= 0;

  const handlePredict = (e) => {
    e.stopPropagation();
    setPredicting(true);
    // Without a catch a failed request was an unhandled rejection and the button just stopped spinning
    Promise.resolve(onPredict(data.symbol))
      .catch(err => reportError(errorMessage(err, `Could not start a prediction for ${data.symbol}`)))
      .finally(() => setPredicting(false));
  };

  return (
    <div
      className={`ticker-card${selected ? ' selected' : ''}${tempPinned ? ' temp-pinned' : ''}`}
      onClick={() => onClick(data.symbol)}
    >
      <div className="ticker-symbol">
        {data.displaySymbol || data.symbol}
        <span className="ticker-actions">
          {onPredict && (
            <button
              className="ticker-order"
              onClick={handlePredict}
              disabled={predicting}
              title={predicting ? 'Generating prediction…' : 'Generate ML prediction'}
              style={{ opacity: predicting ? 0.5 : 1 }}
            >{predicting ? '⏳' : '⚡'}</button>
          )}
          {onOrder && (
            <button
              className="ticker-order"
              onClick={(e) => { e.stopPropagation(); onOrder(data); }}
              title="Create order"
            >$</button>
          )}
          {onRemove && (
            <button
              className="ticker-remove"
              onClick={(e) => { e.stopPropagation(); onRemove(data.symbol); }}
              title="Remove from ticker bar"
            >x</button>
          )}
        </span>
      </div>
      <div className="ticker-price">{formatPrice(data.closePrice)}</div>
      <div className={`ticker-change ${isPositive ? 'positive' : 'negative'}`}>
        {isPositive ? '+' : ''}{change.toFixed(2)}%
      </div>
      <div className="ticker-bidask">
        <span className="bid">{formatPrice(data.bestBid)}</span>
        <span className="ask">{formatPrice(data.bestAsk)}</span>
      </div>
    </div>
  );
}
