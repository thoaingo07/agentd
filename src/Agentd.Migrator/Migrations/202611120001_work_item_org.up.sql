-- 202611120001 work_item_org: a work item's number is unique only within its Azure DevOps organization, and agentd works
-- with several. Each job records its work item's organization (lowercase); existing jobs take their repository's.
ALTER TABLE agentd.jobs ADD COLUMN work_item_org text NOT NULL DEFAULT '';

UPDATE agentd.jobs AS j
   SET work_item_org = lower(r.organization)
  FROM agentd.repositories AS r
 WHERE r.name = j.repo;

-- One active job per work item: per organization and number.
DROP INDEX agentd.ux_jobs_active_work_item;
CREATE UNIQUE INDEX ux_jobs_active_work_item ON agentd.jobs (work_item_org, work_item_id)
    WHERE state NOT IN ('Done', 'Failed', 'Cancelled');
