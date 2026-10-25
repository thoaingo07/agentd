DROP INDEX agentd.ux_jobs_active_work_item;
CREATE UNIQUE INDEX ux_jobs_active_work_item ON agentd.jobs (work_item_id)
    WHERE state NOT IN ('Done', 'Failed', 'Cancelled');
ALTER TABLE agentd.jobs DROP COLUMN work_item_org;
