import {
  AirplaneRegular,
  ArrowUploadRegular,
  ClipboardTaskRegular,
  DatabaseRegular,
  DocumentArrowUpRegular,
  DocumentSearchRegular,
  DocumentTextRegular,
  FlowchartRegular,
  FolderRegular,
  PaymentRegular,
  PersonRegular,
  PinRegular,
  ProhibitedRegular,
  ShieldCheckmarkRegular,
  WrenchRegular,
} from '@fluentui/react-icons';

export type SourceDomainId = 'technical' | 'maintenance' | 'finance' | 'records' | 'contracts';
export type StageIconId = 'auth' | 'adapter' | 'pin' | 'audit' | 'upload' | 'validate' | 'boundary' | 'review';

const domainIcons = {
  technical: AirplaneRegular,
  maintenance: WrenchRegular,
  finance: PaymentRegular,
  records: FolderRegular,
  contracts: DocumentTextRegular,
};

const stageIcons = {
  auth: ShieldCheckmarkRegular,
  adapter: DatabaseRegular,
  pin: PinRegular,
  audit: ClipboardTaskRegular,
  upload: ArrowUploadRegular,
  validate: DocumentSearchRegular,
  boundary: ProhibitedRegular,
  review: PersonRegular,
};

export function FlowIcon({ flow }: { flow: 'sources' | 'pdf' }) {
  const Icon = flow === 'sources' ? FlowchartRegular : DocumentArrowUpRegular;
  return <Icon className="av-df-btn-icon" width={18} height={18} aria-hidden="true" focusable="false" />;
}

export function DomainIcon({ domain }: { domain: SourceDomainId }) {
  const Icon = domainIcons[domain];
  return <Icon className="av-df-domain-svg" width={20} height={20} aria-hidden="true" focusable="false" />;
}

export function StageIcon({ icon }: { icon: StageIconId }) {
  const Icon = stageIcons[icon];
  return <Icon className="av-df-stage-svg" width={18} height={18} aria-hidden="true" focusable="false" />;
}
