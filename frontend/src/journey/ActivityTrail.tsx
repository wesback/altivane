import { useId } from 'react';
import { ActorGlyph } from './Art';
import { formatWhen, type ActivityItem } from './model';

type Props = { business: ActivityItem[] };

/** Shows the application audit trail without implying that historical AI entries are live specialist runs. */
export default function ActivityTrail({ business }: Props) {
  const ids = useId();

  return <aside className="av-activity" aria-labelledby="activity-heading">
    <h2 id="activity-heading">Activity</h2>
    {business.length === 0 ? <p className="av-muted">No application activity has been recorded yet.</p> : (
        <ol>
          {business.map((item) => (
            <li key={item.key} id={`case-activity-${item.key}`} tabIndex={-1} className={`av-activity-${item.actor}`}>
              <span className="av-activity-dot"><ActorGlyph actor={item.actor} size={12} /></span>
              <div>
                <p>{item.what}</p>
                {item.reason && <p className="av-activity-reason">{item.reason}</p>}
                <p className="av-activity-meta">{item.who}, {formatWhen(item.at)}</p>
                {item.sourceRead && <dl id={`${ids}-${item.key}`} className="av-activity-detail" aria-label="Source read details">
                  <dt>Source</dt><dd>{item.sourceRead.sourceId}</dd>
                  <dt>Role</dt><dd>{item.sourceRead.role}</dd>
                  <dt>Outcome</dt><dd>{item.sourceRead.outcome}{item.sourceRead.errorCode ? ` (${item.sourceRead.errorCode})` : ''}</dd>
                  <dt>Records</dt><dd>{item.sourceRead.recordRefs.length === 0 ? 'None'
                    : item.sourceRead.recordRefs.map((ref) => `${ref.sourceId} ${ref.recordId} v${ref.recordVersion}`).join(', ')}</dd>
                </dl>}
              </div>
            </li>
          ))}
        </ol>
      )}
  </aside>;
}
